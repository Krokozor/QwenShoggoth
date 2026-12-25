using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Infrastructure.Shell;

/// <summary>
/// Реализация IShellService поверх ProcessSupport (tree-kill, grace-чтение пайпов —
/// те же грабли, что уже решены в GitService/ProcessRunner, D-7). Паттерн запуска —
/// как в QP ShellTool: cmd /c по умолчанию, powershell через -EncodedCommand
/// (кавычки и не-ASCII безопасны по построению).
///
/// Windows-only (cmd/powershell): на других ОС возвращает понятную ошибку,
/// а не крах (тулзы на не-Windows хосте всё равно не регистрируются).
/// </summary>
public sealed class ShellService : IShellService
{
    /// <summary>Потолок вывода одного процесса (W5-4): защита хоста от OOM.</summary>
    private readonly int _maxOutputChars;

    /// <summary>Диагностика: каждый запуск cmd/powershell виден в логе (pid, команда, исход).</summary>
    private readonly Action<string>? _log;

    private readonly ShellLimits? _limits;
    private readonly SemaphoreSlim _buildGate = new(1, 1);

    /// <summary>
    /// Таймауты best-effort CIM-запроса потомков (FindLiveChildrenAsync):
    /// чтение вывода и грейс на WaitForExit перед kill. Запрос диагностический —
    /// вечно ждать нельзя, а powershell.exe на медленной машине отвечает не сразу.
    /// </summary>
    private static readonly TimeSpan ChildQueryReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ChildQueryExitGrace = TimeSpan.FromMilliseconds(2000);

    public ShellService()
        : this(ProcessSupport.DefaultMaxOutputChars, log: null)
    {
    }

    public ShellService(int maxOutputChars)
        : this(maxOutputChars, log: null)
    {
    }

    public ShellService(Action<string>? log, ShellLimits? limits = null)
        : this(ProcessSupport.DefaultMaxOutputChars, log)
    {
        _limits = limits;
    }

    public ShellService(int maxOutputChars, Action<string>? log)
    {
        _maxOutputChars = Math.Max(maxOutputChars, 1);
        _log = log;
    }

    public async Task<ShellRunResult> RunAsync(
        string workDir,
        string command,
        ShellInterpreter interpreter,
        int timeoutSeconds,
        CancellationToken cancellationToken = default,
        Action<string>? onOutput = null,
        bool isBuild = false)
    {
        if (!isBuild || _limits?.SerializeBuilds != true)
        {
            return await RunProcessAsync(workDir, command, interpreter, timeoutSeconds, cancellationToken, onOutput);
        }

        // ShellService общий для всех проектов. Таймаут самой команды начнётся после ожидания.
        await _buildGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await RunProcessAsync(workDir, command, interpreter, timeoutSeconds, cancellationToken, onOutput);
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private async Task<ShellRunResult> RunProcessAsync(
        string workDir, string command, ShellInterpreter interpreter, int timeoutSeconds,
        CancellationToken cancellationToken, Action<string>? onOutput)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ShellRunResult(-1, "", "shell-тулза доступна только на Windows (cmd/powershell)");
        }

        var powershell = interpreter == ShellInterpreter.PowerShell;
        var startInfo = powershell
            ? new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -EncodedCommand " +
                            Convert.ToBase64String(Encoding.Unicode.GetBytes(WrapPowerShell(command))),
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // PowerShell-преамбула выставляет [Console]::OutputEncoding=UTF8 —
                // читаем как UTF-8, иначе кириллица приедет мохибэком из OEM-кодовой.
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            }
            : new ProcessStartInfo
            {
                FileName = "cmd.exe",
                // chcp 65001 — UTF-8 в консоли, иначе кириллица приедет CP866-мохибэком.
                Arguments = "/c chcp 65001 >nul & " + command,
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"✗ shell не стартовал [{interpreter}]: {ex.Message}");
            return new ShellRunResult(-1, "", $"Не удалось запустить процесс: {ex.Message}");
        }

        _log?.Invoke($"▶ shell pid={process.Id} [{interpreter}]: {Truncate(command)}");

        // W5-4: чтение с капом — без него одна команда с гигантским выводом
        // материализовала бы гигабайты в строке и роняла хост по OOM.
        // onOutput (волна 3 TOOL_VISIBILITY): живой стрим обоих пайпов — чанки
        // приходят из потоков чтения, потребитель (LiveHub) потокобезопасен.
        var stdoutTask = ProcessSupport.ReadCappedAsync(process.StandardOutput, _maxOutputChars, onOutput);
        var stderrTask = ProcessSupport.ReadCappedAsync(process.StandardError, _maxOutputChars, onOutput);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // timeoutSeconds <= 0 → «без таймаута»: CancelAfter не ставим, ждём
        // сколько нужно. Внешняя отмена хода работает — токен линкован.
        if (timeoutSeconds > 0)
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        }

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            _log?.Invoke(timeoutSeconds > 0
                ? $"✗ shell pid={process.Id} — отмена/таймаут {timeoutSeconds}s, дерево убито"
                : $"✗ shell pid={process.Id} — отмена (таймаут не задан), дерево убито");
            ProcessSupport.KillTree(process);

            if (cancellationToken.IsCancellationRequested)
            {
                // Внешняя отмена (ход отменён): без kill процесс-сирота жил бы дальше.
                throw;
            }

            // Таймаут: «сколько успело» — ценная диагностика (лог сервера, прогресс).
            var (partialStdout, _) = await ProcessSupport.SafeAsync(stdoutTask);
            var (partialStderr, _) = await ProcessSupport.SafeAsync(stderrTask);
            return new ShellRunResult(
                -1,
                partialStdout,
                partialStderr,
                TimedOut: true,
                PartialOutput: partialStdout + partialStderr);
        }

        _log?.Invoke($"← shell pid={process.Id} exit={process.ExitCode}");

        // Пайпы читаем с grace-дедлайном (D-7): потомок мог унаследовать хендлы.
        var (output, error, pipesStuck, truncated) = await ProcessSupport.ReadOutputAfterExitAsync(
            stdoutTask, stderrTask, process);
        if (pipesStuck)
        {
            error += "\n[вывод не дочитан: потомок держал пайпы, дерево убито]";
        }

        if (truncated)
        {
            output += $"\n[вывод обрезан: превышен лимит {_maxOutputChars / 1024 / 1024} МБ символов — " +
                      "сузь команду (перенаправь вывод в файл, отфильтруй) ]";
        }

        return new ShellRunResult(process.ExitCode, output, error);
    }

    public Task<(Process Process, string LogPath)> StartDetachedAsync(
        string workDir,
        string command,
        ShellInterpreter interpreter,
        string logPath,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("detach-режим shell доступен только на Windows");
        }

        // W5-7 (волна 5): токен раньше игнорировался — отмена до старта должна
        // отменять, а не запускать процесс в никуда.
        cancellationToken.ThrowIfCancellationRequested();

        var directory = Path.GetDirectoryName(logPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Редирект делает САМА cmd-обёртка: stdio-пайпов НЕТ — иначе дочерний
        // процесс (сервер, игра) удержал бы пайп, и wait вечно висел бы.
        var commandLine = interpreter == ShellInterpreter.PowerShell
            ? "powershell -NoProfile -NonInteractive -EncodedCommand " +
              Convert.ToBase64String(Encoding.Unicode.GetBytes(WrapPowerShell(command)))
            : command;

        // Аудит: cmd разбирает всю строку ЦЕЛИКОМ — несбалансированная кавычка в
        // команде съедает редирект «> лог 2>&1» (он становится частью строки), и
        // вывод detach-процесса молча теряется (пайпов нет, читать нечего).
        // Починить парсинг cmd нельзя, но диагностику даём: var-предупреждение в лог.
        if (interpreter != ShellInterpreter.PowerShell && HasUnbalancedQuotes(command))
        {
            _log?.Invoke(
                "⚠ shell(detach): несбалансированные кавычки в команде — редирект лога " +
                $"мог быть съедён cmd: {Truncate(command)}");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {commandLine} > \"{logPath}\" 2>&1",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("не удалось запустить detach-процесс");
        _log?.Invoke($"▶ shell(detach) pid={process.Id}: {Truncate(commandLine)}");
        return Task.FromResult((process, logPath));
    }

    /// <summary>Команда в лог — обрезанная (команды агентов бывают длинными).</summary>
    private static string Truncate(string text, int max = 160) =>
        text.Length <= max ? text : text[..max] + "…";

    /// <summary>
    /// Эвристика для диагностики detach: число двойных кавычек нечётно — cmd
    /// считает остаток строки строкой в кавычках и проглотит редирект лога.
    /// Точный парсинг cmd сложнее (экранирование, «&amp;» и т.п.), но для
    /// предупреждения в лог достаточно грубого счёта.
    /// </summary>
    private static bool HasUnbalancedQuotes(string text)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (c == '"')
            {
                count++;
            }
        }

        return count % 2 != 0;
    }

    /// <summary>
    /// Обёртка PowerShell: гашение progress-потока (при редиректе stdout прогресс
    /// вываливается в CLIXML-шум) + UTF-8 кодировки консоли (кириллица не гниёт).
    /// </summary>
    internal static string WrapPowerShell(string command) =>
        "$ProgressPreference='SilentlyContinue'; " +
        "[Console]::InputEncoding=[Text.Encoding]::UTF8; " +
        "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
        command;

    /// <summary>
    /// Живые дети процесса (порт QP DetachManager.FindLiveChildrenAsync): WMI через
    /// PowerShell (Get-CimInstance Win32_Process по ParentProcessId) — без зависимости
    /// на System.Management. Best-effort: при любой проблеме (WMI недоступно, таймаут,
    /// парсинг) — пустой список, исключений нет. Для паттерна «start»: cmd-обёртка
    /// вышла сразу, а потомок (игра/сервер) жив — его надо найти и трекать.
    /// </summary>
    public async Task<IReadOnlyList<ChildProcessInfo>> FindLiveChildrenAsync(
        int parentPid,
        CancellationToken cancellationToken = default)
    {
        var result = new List<ChildProcessInfo>();
        if (!OperatingSystem.IsWindows() || cancellationToken.IsCancellationRequested)
        {
            return result;
        }

        try
        {
            var psi = new ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_Process -Filter 'ParentProcessId={parentPid}') | ConvertTo-Json -Compress\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var ps = Process.Start(psi);
            if (ps is null)
            {
                return result;
            }

            var json = await ps.StandardOutput
                .ReadToEndAsync()
                .WaitAsync(ChildQueryReadTimeout, cancellationToken);
            if (!ps.WaitForExit(ChildQueryExitGrace))
            {
                try
                {
                    ps.Kill();
                }
                catch (InvalidOperationException)
                {
                    // уже завершился
                }

                return result;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            using var doc = JsonDocument.Parse(json);
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            foreach (var element in elements)
            {
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("ProcessId", out var pidElement)
                    || pidElement.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                var name = element.TryGetProperty("Name", out var nameElement)
                    ? nameElement.GetString() ?? "?"
                    : "?";

                // conhost.exe — хост консольного окна, а не приложение агента:
                // WMI показывает его потомком cmd при запуске консольных приложений
                // (шум в трекинге и уведомлениях). Фильтруем.
                if (name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(new ChildProcessInfo(pidElement.GetInt32(), name));
            }
        }
        catch
        {
            // best-effort: WMI недоступно / таймаут / парсинг — детей нет, ошибки нет
        }

        return result;
    }

    /// <summary>
    /// Убить деревья процессов, чья командная строка ссылается на любой из путей
    /// (сироты с потерянным реестром: cmd-обёртка detach держит редирект лога в
    /// командной строке, потомки унаследовали хендл на файл). Один CIM-запрос на
    /// весь список, фильтр в памяти; best-effort: при любой проблеме — 0, исключений
    /// нет (вызывающий повторит удаление и отчитается честно).
    /// </summary>
    public async Task<int> KillProcessesReferencingAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0 || !OperatingSystem.IsWindows() || cancellationToken.IsCancellationRequested)
        {
            return 0;
        }

        try
        {
            var psi = new ProcessStartInfo(
                "powershell.exe",
                "-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_Process) | " +
                "Select-Object ProcessId, CommandLine | ConvertTo-Json -Compress\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var ps = Process.Start(psi);
            if (ps is null)
            {
                return 0;
            }

            var json = await ps.StandardOutput
                .ReadToEndAsync()
                .WaitAsync(ChildQueryReadTimeout, cancellationToken);
            if (!ps.WaitForExit(ChildQueryExitGrace))
            {
                try
                {
                    ps.Kill();
                }
                catch (InvalidOperationException)
                {
                    // уже завершился
                }

                return 0;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return 0;
            }

            using var doc = JsonDocument.Parse(json);
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];

            var killed = 0;
            foreach (var element in elements)
            {
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("ProcessId", out var pidElement)
                    || pidElement.ValueKind != JsonValueKind.Number
                    || !element.TryGetProperty("CommandLine", out var cmdElement)
                    || cmdElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var commandLine = cmdElement.GetString();
                if (commandLine is null
                    || !paths.Any(path => commandLine.Contains(path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                try
                {
                    using var probe = Process.GetProcessById(pidElement.GetInt32());
                    probe.Kill(entireProcessTree: true);
                    killed++;
                }
                catch (Exception)
                {
                    // Уже мёртв / отказ доступа — best-effort.
                }
            }

            return killed;
        }
        catch
        {
            // best-effort: WMI недоступно / таймаут / парсинг — сирот не тронули.
            return 0;
        }
    }
}