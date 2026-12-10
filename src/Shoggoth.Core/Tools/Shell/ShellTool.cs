using System.Text;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Запуск shell-команд в worktree агента (порт QP ShellTool, DESIGN.md §18).
///
/// Режимы:
/// - sync (по умолчанию): таймаут → kill дерева + partial output; отмена → kill + rethrow;
/// - detach=true: фоновый процесс без пайпов, лог в data/agents/&lt;id&gt;/detach/,
///   переживает ход; выход отслеживает DetachedProcessManager → wake агента;
/// - action=list: свои detach-процессы (pid, команда, лог).
///
/// «Опасные команды» (QP DangerousPatterns): осознанно БЕЗ confirm-диалога —
/// у агента нет UI-канала подтверждения mid-turn, а позиция v1: агент доверенный
/// (DESIGN.md §2, безопасность — «вишенка на торте»). Позиция зафиксирована здесь,
/// чтобы не потерялась.
/// </summary>
public sealed class ShellTool : ITool
{
    private readonly ToolLimitsOptions _limits;
    private readonly IShellService _shell;
    private readonly DetachedProcessManager _detached;

    public ShellTool(ToolLimitsOptions limits, IShellService shell, DetachedProcessManager detached)
    {
        _limits = limits;
        _shell = shell;
        _detached = detached;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = "shell",
        Description =
            "Выполнить shell-команду в рабочей директории агента (cmd.exe /c по умолчанию, " +
            "interpreter=powershell — через EncodedCommand, кавычки/не-ASCII безопасны). " +
            "Возвращает код выхода и вывод. detach=true — фоновый процесс (сервер, игра, долгий билд): " +
            "вывод в лог, процесс живёт после хода, о завершении придёт уведомление. " +
            "action=list — список своих фоновых процессов.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"command":{"type":"string","description":"Команда для запуска"},"timeout_seconds":{"type":"integer","description":"Таймаут (по умолчанию из настроек)"},"interpreter":{"type":"string","enum":["cmd","powershell"],"description":"Интерпретатор"},"detach":{"type":"boolean","description":"Запустить фоновым процессом"},"action":{"type":"string","enum":["run","list"],"description":"run (по умолчанию) или list"}},"required":[]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var action = ToolArguments.GetString(document, "action") ?? "run";
        if (string.Equals(action, "list", StringComparison.OrdinalIgnoreCase))
        {
            return FormatList(context);
        }

        var command = ToolArguments.GetString(document, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return "Error: 'command' обязателен для action=run";
        }

        if (context.WorkDir is null)
        {
            return "Error: у агента нет рабочей директории (назначь задачу)";
        }

        var interpreter = ToolArguments.GetString(document, "interpreter") ?? "cmd";
        var timeout = Math.Clamp(
            ToolArguments.GetInt(document, "timeout_seconds", _limits.Shell.DefaultTimeoutSeconds),
            1,
            _limits.Shell.MaxTimeoutSeconds);
        var detach = ToolArguments.GetBool(document, "detach");

        return detach
            ? await RunDetachedAsync(context, command, interpreter, cancellationToken)
            : await RunSyncAsync(context, command, interpreter, timeout, cancellationToken);
    }

    private async Task<string> RunSyncAsync(
        ToolContext context, string command, string interpreter, int timeout,
        CancellationToken cancellationToken)
    {
        var result = await _shell.RunAsync(
            context.WorkDir!, command, interpreter, timeout, cancellationToken);

        if (result.TimedOut)
        {
            var partial = (result.PartialOutput ?? string.Empty).Trim();
            return "Error: таймаут " + timeout + "s — процесс убит" +
                   (partial.Length > 0 ? "\n--- partial output ---\n" + partial : string.Empty);
        }

        var output = result.Combined.Trim();
        var header = $"exit code: {result.ExitCode}";
        return output.Length == 0 ? header : header + "\n" + output;
    }

    private async Task<string> RunDetachedAsync(
        ToolContext context, string command, string interpreter,
        CancellationToken cancellationToken)
    {
        if (context.ResolveAgentPath is null)
        {
            return "Error: detach-режим требует каталог данных агента (недоступен в этом контексте)";
        }

        var logPath = context.ResolveAgentPath(
            $"detach/detach_{DateTime.UtcNow:yyyyMMdd-HHmmss}_{Guid.NewGuid().ToString("N")[..8]}.log");

        System.Diagnostics.Process process;
        try
        {
            (process, logPath) = await _shell.StartDetachedAsync(
                context.WorkDir!, command, interpreter, logPath, cancellationToken);
        }
        catch (Exception ex)
        {
            return $"Error: не удалось запустить detach-процесс: {ex.Message}";
        }

        _detached.Track(context.AgentId, process.Id, command, logPath, process);

        // Короткий поллинг (100 мс, до 2 с): поймать мгновенный краш (опечатка в
        // пути и т.п.) — раньше фиксированная пауза (урок QP).
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!process.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, cancellationToken);
        }

        if (process.HasExited)
        {
            var tail = ReadLogTail(logPath, 10);
            var exitCode = SafeExitCode(process);
            return $"detached: процесс завершился сразу (код {exitCode}). Лог: {logPath}{tail}";
        }

        return $"detached: запущен (pid {process.Id}). Лог: {logPath}\n" +
               "Процесс переживает ход; о завершении придёт уведомление. " +
               "Список своих фоновых процессов: shell action=list.";
    }

    private string FormatList(ToolContext context)
    {
        var processes = _detached.List(context.AgentId);
        if (processes.Count == 0)
        {
            return "Фоновых процессов нет.";
        }

        var sb = new StringBuilder("Фоновые процессы:");
        foreach (var p in processes)
        {
            sb.Append("\n- pid ").Append(p.Pid)
              .Append(" [").Append(p.StartedAt.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
              .Append(p.Command)
              .Append("\n  лог: ").Append(p.LogPath);
        }

        return sb.ToString();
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

    private static int SafeExitCode(System.Diagnostics.Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }
}