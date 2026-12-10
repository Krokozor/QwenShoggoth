using System.Text;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Интерактивный терминал (порт QP PtyTools, DESIGN.md §18): pty_start/pty_send/pty_read.
/// Процесс на псевдоконсоли (ConPTY) — «настоящий терминал»: ReadConsole
/// («нажмите любую клавишу»), stdin-промпты, TUI. Для простых команд без интерактива —
/// shell; для GUI-окон — отдельная история (не v1).
///
/// Трекинг выходов — общий с shell detach (DetachedProcessManager): уведомление
/// агенту, когда процесс завершится. Хендлы PTY — в памяти сервиса: после рестарта
/// хоста процесс можно читать (лог) и ждать (exit), но печатать в него нельзя.
/// </summary>
public static class PtyTools
{
    /// <summary>
    /// Преамбула PowerShell на PTY: кодировки консоли → UTF-8 (иначе ввод/вывод
    /// декодируются в OEM-кодировке и кириллица гниёт) + гашение progress-шума.
    /// </summary>
    internal const string PowerShellPreamble =
        "[Console]::InputEncoding=[Text.Encoding]::UTF8; " +
        "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
        "$ProgressPreference='SilentlyContinue'; ";

    public static void RegisterAll(
        InMemoryToolRegistry registry,
        IPtyService pty,
        DetachedProcessManager detached)
    {
        registry.Register(new PtyStartTool(pty, detached));
        registry.Register(new PtySendTool(pty));
        registry.Register(new PtyReadTool(pty));
    }
}

public sealed class PtyStartTool : ITool
{
    private readonly IPtyService _pty;
    private readonly DetachedProcessManager _detached;

    public PtyStartTool(IPtyService pty, DetachedProcessManager detached)
    {
        _pty = pty;
        _detached = detached;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.PtyStart,
        Description =
            "Запустить процесс на псевдоконсоли (настоящий терминал: ReadConsole, stdin-промпты, " +
            "«нажмите любую клавишу», TUI). Вывод — в лог; процесс отслеживается, о завершении " +
            "придёт уведомление. Ввод — pty_send, чтение нового вывода — pty_read. Для команд БЕЗ " +
            "интерактива используй shell.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"command":{"type":"string","description":"Командная строка (cmd-синтаксис по умолчанию)"},"interpreter":{"type":"string","enum":["cmd","powershell"],"description":"Интерпретатор"}},"required":["command"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "Error: pty_start доступен только на Windows (ConPTY)";
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var command = ToolArguments.GetString(document, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return "Error: command обязателен";
        }

        if (context.WorkDir is null)
        {
            return "Error: у агента нет рабочей директории (назначь задачу)";
        }

        if (context.ResolveAgentPath is null)
        {
            return "Error: pty_start требует каталог данных агента (недоступен в этом контексте)";
        }

        var interpreterText = ToolArguments.GetString(document, "interpreter");
        if (!ShellInterpreters.TryParse(interpreterText, out var interpreter))
        {
            return $"Error: неизвестный интерпретатор «{interpreterText}» (допустимы: cmd, powershell)";
        }

        var commandLine = interpreter == ShellInterpreter.PowerShell
            ? "powershell -NoProfile -NonInteractive -EncodedCommand " +
              Convert.ToBase64String(Encoding.Unicode.GetBytes(PtyTools.PowerShellPreamble + command))
            : $"cmd /c chcp 65001 >nul & {command}";

        var logPath = context.ResolveAgentPath(
            $"detach/pty_{DateTime.UtcNow:yyyyMMdd-HHmmss}_{Guid.NewGuid().ToString("N")[..8]}.log");

        int pid;
        try
        {
            (pid, logPath) = await _pty.StartAsync(
                commandLine, context.WorkDir, logPath, context.AgentId, cancellationToken);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }

        // Трекинг как у detach: уведомление о выходе агенту.
        _detached.Track(context.AgentId, pid, command, logPath);

        // Мгновенный краш (опечатка в команде) — короткий поллинг, как в shell detach.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (_pty.IsRunning(pid) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, cancellationToken);
        }

        if (!_pty.IsRunning(pid))
        {
            // Процесс мёртв — снимаем с трекинга (тулз уже отчитался), иначе
            // поллинг хоста пришлёт лишнее «процесс завершился» поверх ответа.
            _detached.Forget(context.AgentId, pid, -1);
            var tail = ReadLogTail(logPath, 10);
            return $"pty: процесс завершился сразу. Лог: {logPath}{tail}";
        }

        return $"pty: запущен (pid {pid}). Лог: {logPath}\n" +
               "Ввод — pty_send (текст/клавиши), чтение нового вывода — pty_read. " +
               "О завершении придёт уведомление.";
    }

    private static string ReadLogTail(string logPath, int lines)
    {
        try
        {
            if (!File.Exists(logPath))
            {
                return string.Empty;
            }

            var tail = File.ReadLines(logPath).TakeLast(lines).ToList();
            return tail.Count == 0
                ? string.Empty
                : "\n--- хвост лога ---\n" + string.Join("\n", tail);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }
}

public sealed class PtySendTool : ITool
{
    private readonly IPtyService _pty;

    public PtySendTool(IPtyService pty) => _pty = pty;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.PtySend,
        Description =
            "Напечатать в терминал PTY-процесса (запущенного через pty_start): текст и/или " +
            "спецклавишу. Клавиши: enter, tab, escape, backspace, ctrl_c, ctrl_d, up, down, " +
            "left, right, home, end, delete, insert, f1-f12. Переводы строк в тексте → Enter. " +
            "После отправки читай ответ через pty_read. Для «press any key» отправь любую клавишу.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"pid":{"type":"integer","description":"PID процесса из pty_start"},"text":{"type":"string","description":"Текст (UTF-8; переводы строк → Enter)"},"key":{"type":"string","description":"Спецклавиша после текста"},"enter":{"type":"boolean","description":"Нажать Enter после (по умолчанию true)"}},"required":["pid"]}""",
    };

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var pid = ToolArguments.GetInt(document, "pid", 0);
        if (pid <= 0)
        {
            return Task.FromResult("Error: обязателен pid (из pty_start)");
        }

        var text = ToolArguments.GetString(document, "text") ?? string.Empty;
        var key = ToolArguments.GetString(document, "key") ?? string.Empty;
        var enter = ToolArguments.GetBool(document, "enter", true);

        var (bytes, error) = BuildInputBytes(text, key, enter);
        if (error is not null)
        {
            return Task.FromResult($"Error: {error}");
        }

        try
        {
            _pty.Send(pid, context.AgentId, bytes);
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return Task.FromResult($"Error: не удалось отправить ввод: {ex.Message}");
        }

        return Task.FromResult($"Отправлено {bytes.Length} байт в pid {pid}");
    }

    /// <summary>Собрать байты ввода: текст (UTF-8, \n→\r) + спецклавиша + Enter.</summary>
    internal static (byte[] Bytes, string? Error) BuildInputBytes(string text, string key, bool enter)
    {
        var buffer = new List<byte>();
        if (text.Length > 0)
        {
            buffer.AddRange(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r")));
        }

        if (key.Length > 0)
        {
            if (!TryGetKeyBytes(key, out var keyBytes))
            {
                return ([], $"неизвестная клавиша '{key}' (доступны: enter, tab, escape, backspace, " +
                           "ctrl_c, ctrl_d, up, down, left, right, home, end, delete, insert, f1-f12)");
            }

            buffer.AddRange(keyBytes);
        }

        if (enter)
        {
            buffer.Add(0x0D);
        }

        if (buffer.Count == 0)
        {
            return ([], "нечего отправлять (text пуст и key не задан)");
        }

        return ([..buffer], null);
    }

    /// <summary>Спецклавиша → байты терминала (ANSI/VT-последовательности + контрольные).</summary>
    internal static bool TryGetKeyBytes(string key, out byte[] bytes)
    {
        static byte[] Seq(params byte[] codes) => codes;
        const byte Esc = 0x1B;
        bytes = key.ToLowerInvariant() switch
        {
            "enter" => [0x0D],
            "tab" => [0x09],
            "escape" => [Esc],
            "backspace" => [0x08],
            "ctrl_c" => [0x03],
            "ctrl_d" => [0x04],
            "up" => Seq(Esc, (byte)'[', (byte)'A'),
            "down" => Seq(Esc, (byte)'[', (byte)'B'),
            "right" => Seq(Esc, (byte)'[', (byte)'C'),
            "left" => Seq(Esc, (byte)'[', (byte)'D'),
            "home" => Seq(Esc, (byte)'[', (byte)'H'),
            "end" => Seq(Esc, (byte)'[', (byte)'F'),
            "delete" => Seq(Esc, (byte)'[', (byte)'3', (byte)'~'),
            "insert" => Seq(Esc, (byte)'[', (byte)'2', (byte)'~'),
            "f1" => Seq(Esc, (byte)'O', (byte)'P'),
            "f2" => Seq(Esc, (byte)'O', (byte)'Q'),
            "f3" => Seq(Esc, (byte)'O', (byte)'R'),
            "f4" => Seq(Esc, (byte)'O', (byte)'S'),
            "f5" => Seq(Esc, (byte)'[', (byte)'1', (byte)'5', (byte)'~'),
            "f6" => Seq(Esc, (byte)'[', (byte)'1', (byte)'7', (byte)'~'),
            "f7" => Seq(Esc, (byte)'[', (byte)'1', (byte)'8', (byte)'~'),
            "f8" => Seq(Esc, (byte)'[', (byte)'1', (byte)'9', (byte)'~'),
            "f9" => Seq(Esc, (byte)'[', (byte)'2', (byte)'0', (byte)'~'),
            "f10" => Seq(Esc, (byte)'[', (byte)'2', (byte)'1', (byte)'~'),
            "f11" => Seq(Esc, (byte)'[', (byte)'2', (byte)'3', (byte)'~'),
            "f12" => Seq(Esc, (byte)'[', (byte)'2', (byte)'4', (byte)'~'),
            _ => [],
        };
        return bytes.Length > 0;
    }
}

public sealed class PtyReadTool : ITool
{
    private readonly IPtyService _pty;

    public PtyReadTool(IPtyService pty) => _pty = pty;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.PtyRead,
        Description =
            "Прочитать НОВЫЙ вывод PTY-процесса (запущенного через pty_start): всё, что появилось " +
            "с момента предыдущего pty_read для этого pid (курсор per-pid), поэтому цикл REPL " +
            "самовыравнивается: send → read → send → read. Пусто — нового вывода нет. Полная " +
            "история — в лог-файле (read_file).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"pid":{"type":"integer","description":"PID процесса из pty_start"},"max_bytes":{"type":"integer","description":"Максимум байт за вызов (по умолчанию 65536)"}},"required":["pid"]}""",
    };

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var pid = ToolArguments.GetInt(document, "pid", 0);
        if (pid <= 0)
        {
            return Task.FromResult("Error: обязателен pid (из pty_start)");
        }

        var maxBytes = ToolArguments.GetInt(document, "max_bytes", 65536);
        try
        {
            var text = _pty.ReadNew(pid, context.AgentId, maxBytes);
            return Task.FromResult(string.IsNullOrEmpty(text) ? "(нового вывода нет)" : text);
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }
}