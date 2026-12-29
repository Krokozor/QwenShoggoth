using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// shell-тулза: синхронный запуск, таймаут с partial output, powershell-интерпретатор,
/// detach + трекинг выходов. Windows-only (cmd/powershell) — на других ОС скип.
/// </summary>
public class ShellToolTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_shelltools_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ToolLimitsOptions _limits = new();
    private readonly ShellService _shell = new();
    private readonly DetachedProcessManager _manager = new();
    private readonly ToolContext _context;

    public ShellToolTests()
    {
        Directory.CreateDirectory(_root);
        _context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDir = _root,
            ResolveAgentPath = relative => Path.Combine(_root, "_data", relative),
        };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    private ShellTool CreateTool() => new(_limits, _shell, _manager);

    [Fact]
    public async Task Run_Echo_ExitCodeAndOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await CreateTool().ExecuteAsync(
            """{"command":"echo hello"}""", _context);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("hello", result);
    }

    [Fact]
    public async Task Build_WaitCanBeCancelled_AndOrdinaryCommandsStillRun()
    {
        if (!OperatingSystem.IsWindows()) return;

        _limits.Shell.SerializeBuilds = true;
        var shell = new ShellService(log: null, limits: _limits.Shell);
        var tool = new ShellTool(_limits, shell, _manager);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _context.ReportOutput = _ => started.TrySetResult();
        var first = tool.ExecuteAsync(
            """{"command":"echo started & ping -n 30 127.0.0.1 > nul","is_build":true}""", _context, stop.Token);
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        Task<ShellRunResult> next;
        try
        {
            await started.Task.WaitAsync(stop.Token);
            using var cancel = new CancellationTokenSource();
            var waiting = shell.RunAsync(other, "echo bad > unexpected", ShellInterpreter.Cmd, 5,
                cancel.Token, isBuild: true);
            var ordinary = await shell.RunAsync(other, "echo ok", ShellInterpreter.Cmd, 5, stop.Token);
            Assert.Equal(0, ordinary.ExitCode);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.False(File.Exists(Path.Combine(other, "unexpected")));

            next = shell.RunAsync(other, "echo next", ShellInterpreter.Cmd, 5, isBuild: true);
        }
        finally
        {
            stop.Cancel();
        }

        // Отмена владельца разблокирует следующую сборку.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(0, (await next.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
    }

    [Fact]
    public async Task Build_DetachIsRejectedBeforeLaunch()
    {
        var result = await CreateTool().ExecuteAsync(
            """{"command":"echo test","is_build":true,"detach":true}""", _context);
        Assert.Contains("detach", result);
        Assert.Empty(_manager.List(_context.AgentId));
    }

    [Fact]
    public async Task Run_NonZeroExitCode_Reported()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await CreateTool().ExecuteAsync(
            """{"command":"exit /b 3"}""", _context);

        Assert.Contains("exit code: 3", result);
    }

    [Fact]
    public async Task Run_Timeout_KillsAndReportsPartial()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // ping -n 6 ≈ 5 секунд; таймаут 1s → kill + сообщение о таймауте.
        var result = await CreateTool().ExecuteAsync(
            """{"command":"ping -n 6 127.0.0.1 > nul","timeout_seconds":1}""", _context);

        Assert.Contains("таймаут", result);
    }

    // ── -1 = «без таймаута» (легитимное значение в настройках shell) ─────

    // Дольше минимального таймаута 1 с. Маркер появляется только после ожидания.
    private const string SlowCommand =
        "powershell.exe -NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; Start-Sleep -Seconds 2; Write-Output completed\"";

    [Fact]
    public async Task Run_DefaultTimeoutMinusOne_CommandCompletes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Дефолт -1: команда без timeout_seconds ждёт сколько нужно
        // (старый клампинг превратил бы -1 в 1s и убил процесс).
        _limits.Shell.DefaultTimeoutSeconds = -1;

        var result = await CreateTool().ExecuteAsync(
            JsonSerializer.Serialize(new { command = SlowCommand }), _context);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("completed", result);
        Assert.DoesNotContain("таймаут", result);
    }

    [Fact]
    public async Task Run_ExplicitMinusOne_InfiniteCap_CommandCompletes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Потолок -1 (без потолка): явный timeout_seconds=-1 от модели —
        // «без таймаута», команда completes.
        _limits.Shell.MaxTimeoutSeconds = -1;

        var result = await CreateTool().ExecuteAsync(
            JsonSerializer.Serialize(new { command = SlowCommand, timeout_seconds = -1 }), _context);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("completed", result);
        Assert.DoesNotContain("таймаут", result);
    }

    [Fact]
    public async Task Run_ExplicitMinusOne_FiniteCap_ClampedToTimeout()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Потолок конечен (600 по умолчанию): модель не может запросить
        // «вечно» через -1 — кламп в [1..потолок] → 1s → таймаут.
        var result = await CreateTool().ExecuteAsync(
            """{"command":"ping -n 6 127.0.0.1 > nul","timeout_seconds":-1}""", _context);

        Assert.Contains("таймаут", result);
    }

    [Fact]
    public async Task Run_Powershell_UnicodeSafe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await CreateTool().ExecuteAsync(
            """{"command":"Write-Output 'привет мир'","interpreter":"powershell"}""", _context);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("привет мир", result);
    }

    [Fact]
    public async Task Run_NoWorkDir_Error()
    {
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await CreateTool().ExecuteAsync("""{"command":"echo hi"}""", context);

        Assert.Contains("нет рабочей директории", result);
    }

    [Fact]
    public async Task Detach_TracksProcess_ListShowsIt_ExitNotified()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Команда остаётся живой до конца двухсекундного CrashProbe и action=list.
        var exits = new List<DetachedExit>();
        _manager.OnExit = exits.AddRange;
        using var gate = new WindowsProcessGate();
        var result = await CreateTool().ExecuteAsync(
            JsonSerializer.Serialize(new { command = gate.Command, detach = true }), _context);

        Assert.Contains("detached", result);
        Assert.Contains("запущен", result);
        var exit = await VerifyDetachedExitAsync(gate, result, exits, timeoutSeconds: 10);
        Assert.Equal(0, exit.ExitCode);
        Assert.True(int.TryParse(await File.ReadAllTextAsync(exit.LogPath), out var childPid));
        Assert.NotEqual(exit.Pid, childPid); // В реестре сама cmd-обёртка.
    }

    [Fact]
    public async Task Detach_ImmediateCrash_ReportsWithLogTail()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await CreateTool().ExecuteAsync(
            """{"command":"this_command_does_not_exist_12345","detach":true}""", _context);

        Assert.Contains("завершился сразу", result);
    }

    [Fact]
    public async Task Detach_CmdExitsButChildAlive_ChildTrackedAndNotified()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // cmd выходит сразу. Тулза должна найти живого потомка через WMI.
        var exits = new List<DetachedExit>();
        _manager.OnExit = exits.AddRange;
        using var gate = new WindowsProcessGate();
        var command = "start /b " + gate.Command;
        var result = await CreateTool().ExecuteAsync(
            JsonSerializer.Serialize(new { command, detach = true }), _context);

        Assert.Contains("породил", result);
        Assert.Contains("powershell.exe", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("завершился сразу", result);

        var exit = await VerifyDetachedExitAsync(gate, result, exits, timeoutSeconds: 25);
        Assert.Equal(command, exit.Command);
        Assert.Equal(exit.Pid.ToString(), (await File.ReadAllTextAsync(exit.LogPath)).Trim());
    }

    private async Task<DetachedExit> VerifyDetachedExitAsync(
        WindowsProcessGate gate, string result, List<DetachedExit> exits, int timeoutSeconds)
    {
        var tracked = Assert.Single(_manager.List(_context.AgentId));
        using var process = System.Diagnostics.Process.GetProcessById(tracked.Pid);
        Assert.False(process.HasExited);
        Assert.Contains($"pid {tracked.Pid})", result);
        var list = await CreateTool().ExecuteAsync("""{"action":"list"}""", _context);
        Assert.Contains($"pid {tracked.Pid} ", list);
        Assert.Contains(tracked.Command, list);
        _manager.PollExits();
        Assert.Empty(exits);

        gate.Release();
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (exits.Count == 0 && DateTime.UtcNow < deadline)
        {
            _manager.PollExits();
            await Task.Delay(100);
        }

        _manager.PollExits(); // Повторный опрос не дублирует уведомление.
        var exit = Assert.Single(exits);
        Assert.True(process.HasExited);
        Assert.Equal(tracked.Pid, exit.Pid);
        Assert.Empty(_manager.List(_context.AgentId));
        return exit;
    }

    [Fact]
    public async Task FindLiveChildren_PingChildOfCmd_Found()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // cmd /c ping: cmd ЖДЁТ ping, ping — его прямой потомок (ParentProcessId).
        var psi = new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", "/c ping -n 8 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var parent = System.Diagnostics.Process.Start(psi)!;
        try
        {
            var children = await _shell.FindLiveChildrenAsync(parent.Id);
            Assert.Contains(
                children,
                c => c.Name.Equals("ping.exe", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try
            {
                parent.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // уже завершился
            }
        }
    }

    // ── W5-4 (волна 5): кап вывода процесса ───────────────────────────────

    [Fact]
    public async Task Run_OutputExceedsCap_TruncatedWithNote()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Кап 500 символов; команда выдаёт ~5000 — хвост отбрасывается (drain),
        // процесс не блокируется, в выводе пометка об обрезке.
        var shell = new ShellService(maxOutputChars: 500);
        var tool = new ShellTool(_limits, shell, _manager);
        var result = await tool.ExecuteAsync(
            """{"command":"powershell -NoProfile -Command \"'x' * 5000\"","interpreter":"powershell"}""",
            _context);

        Assert.Contains("обрезан", result);
        // Полный вывод (5000 символов) не материализовался: результат ограничен
        // капом + пометкой + заголовком.
        Assert.True(result.Length < 1500, $"result too long: {result.Length}");
    }

    [Fact]
    public async Task Run_OutputWithinCap_NotTruncated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var shell = new ShellService(maxOutputChars: 100_000);
        var tool = new ShellTool(_limits, shell, _manager);
        // ASCII — cmd печатает в OEM-кодировке, кириллица без chcp исказилась бы.
        var result = await tool.ExecuteAsync("""{"command":"echo cap-ok"}""", _context);

        Assert.Contains("cap-ok", result);
        Assert.DoesNotContain("обрезан", result);
    }

    // ── W5-6 (волна 5): ошибки OnExit рапортуются, не глушатся ────────────

    [Fact]
    public void DetachedManager_OnExitThrows_ReportedViaOnError_PollingSurvives()
    {
        var errors = new List<string>();
        var exits = new List<DetachedExit>();
        _manager.OnExit = _ => throw new InvalidOperationException("boom");
        _manager.OnError = errors.Add;

        // Поллинг без трacking-записей — пустой, но не падает.
        _manager.PollExits();
        Assert.Empty(errors);

        // Записи нет — эмулируем через Track + немедленный выход процесса.
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = System.Diagnostics.Process.Start(psi)!;
        _manager.Track(AgentId.New(), process.Id, "cmd /c exit 0", "log.txt", process);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (exits.Count == 0 && errors.Count == 0 && DateTime.UtcNow < deadline)
        {
            _manager.PollExits();
            Thread.Sleep(50);
        }

        // OnExit бросает → ошибка ушла в OnError, поллинг жив.
        Assert.Contains(errors, e => e.Contains("boom"));
    }
}