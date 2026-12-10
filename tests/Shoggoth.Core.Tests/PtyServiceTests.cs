using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// PtyService на реальном ConPTY (волна 5, W5-1/W5-2/W5-3): живость сессии,
/// чистка мёртвых, UTF-8 на границе чанков, владельческая изоляция.
/// Windows-only (ConPTY) — на других ОС скип.
/// </summary>
public class PtyServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_ptyservice_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly PtyService _pty = new();
    private readonly AgentId _agent = AgentId.New();
    private readonly AgentId _otherAgent = AgentId.New();

    public PtyServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _pty.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    private string Log(string name) => Path.Combine(_root, name + ".log");

    private static async Task<bool> WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return condition();
    }

    [Fact]
    public async Task Start_ImmediateExit_IsRunningFalse_SessionCleaned()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (pid, _) = await _pty.StartAsync("cmd /c exit 0", _root, Log("fast"), _agent);

        // W5-1: раньше IsRunning смотрел только на членство в словаре и всегда
        // возвращал true — детект мгновенного краша в pty_start был мёртвым кодом.
        Assert.True(await WaitUntil(() => !_pty.IsRunning(pid), TimeSpan.FromSeconds(10)));
        Assert.False(_pty.IsRunning(pid)); // идемпотентно, сессия удалена
    }

    [Fact]
    public async Task Send_DeadProcess_ClearMessage()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (pid, _) = await _pty.StartAsync("cmd /c exit 0", _root, Log("dead"), _agent);

        // Ждём выхода процесса, НЕ трогая PtyService (сессия должна остаться).
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var exited = false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                exited = p.HasExited;
            }
            catch (ArgumentException)
            {
                exited = true;
            }

            if (exited)
            {
                break;
            }

            await Task.Delay(100);
        }

        var ex = Assert.Throws<InvalidOperationException>(() => _pty.Send(pid, _agent, [0x0D]));
        Assert.Contains("завершился", ex.Message);
    }

    [Fact]
    public async Task ReadNew_DeadProcess_ReturnsTail_UntilCleanup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (pid, _) = await _pty.StartAsync(
            "cmd /c chcp 65001 >nul & echo финальный-вывод", _root, Log("tail"), _agent);

        // Ждём завершения процесса, не трогая IsRunning (сессия должна остаться).
        await Task.Delay(1500);

        // Мёртвая сессия читается: финальный вывод не потерян.
        var tail = _pty.ReadNew(pid, _agent, 256);
        Assert.Contains("финальный-вывод", tail);

        // Очистка убирает мёртвую сессию — после этого чтение отклоняется.
        _pty.CleanupDeadSessions();
        Assert.Throws<InvalidOperationException>(() => _pty.ReadNew(pid, _agent, 256));
    }

    [Fact]
    public async Task ReadNew_MultibyteAcrossChunkBoundaries_NotCorrupted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // W5-2: 200 символов «€» (3 байта каждый = 600 байт) — чтение чанками
        // по 256 байт гарантированно рвёт UTF-8 последовательности посередине.
        // Старый код давал U+FFFD на каждой границе; персистентный Decoder — нет.
        // (В PowerShell нет char-литералов — берём [char]0x20AC и умножением строк.)
        var script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                     "[Console]::Write(([char]0x20AC).ToString() * 200)";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var (pid, _) = await _pty.StartAsync(
            $"powershell -NoProfile -NonInteractive -EncodedCommand {encoded}",
            _root, Log("utf8"), _agent);

        // Ждём завершения процесса и дренажа reader'а.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var exited = false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                exited = p.HasExited;
            }
            catch (ArgumentException)
            {
                exited = true;
            }

            if (exited)
            {
                break;
            }

            await Task.Delay(100);
        }

        await Task.Delay(500);

        // Читаем всё до пустого. В потоке также ANSI-последовательности инициализации
        // консоли (clear/title) — их Presence не важен, важны «€» и отсутствие U+FFFD.
        var sb = new StringBuilder();
        for (var i = 0; i < 20; i++)
        {
            var chunk = _pty.ReadNew(pid, _agent, 256);
            if (string.IsNullOrEmpty(chunk))
            {
                break;
            }

            sb.Append(chunk);
            await Task.Delay(50);
        }

        var text = sb.ToString();
        Assert.DoesNotContain('\uFFFD', text);
        Assert.Contains(new string('\u20AC', 200), text);
    }

    [Fact]
    public async Task Send_ReadNew_OtherAgent_Rejected()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // W5-3: pid чужого агента — не «неизвестный pid», а явный отказ.
        var (pid, _) = await _pty.StartAsync(
            "cmd /c ping -n 3 127.0.0.1 >nul", _root, Log("owner"), _agent);

        var sendEx = Assert.Throws<InvalidOperationException>(
            () => _pty.Send(pid, _otherAgent, [0x0D]));
        Assert.Contains("другому агенту", sendEx.Message);

        var readEx = Assert.Throws<InvalidOperationException>(
            () => _pty.ReadNew(pid, _otherAgent, 256));
        Assert.Contains("другому агенту", readEx.Message);

        // Владелец — не ограничен.
        _pty.ReadNew(pid, _agent, 256);
    }

    [Fact]
    public async Task IsRunning_UnknownPid_False()
    {
        Assert.False(_pty.IsRunning(999_999));
    }
}