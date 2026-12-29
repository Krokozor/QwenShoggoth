using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// DetachedProcessManager: персист processes.json (переживает рестарт хоста),
/// батч-уведомления о выходах, Forget (без лишнего уведомления), потолок записей.
/// </summary>
public class DetachedProcessManagerTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_detachmgr_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly List<System.Diagnostics.Process> _started = [];

    public DetachedProcessManagerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var process in _started)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // best-effort уборка
            }

            process.Dispose();
        }

        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    /// <summary>Зеркало персистентной записи менеджера (для проверок файла).</summary>
    private sealed record PersistedRecord(
        int Pid,
        string Command,
        string LogPath,
        DateTimeOffset StartedAt,
        bool Alive,
        int? ExitCode,
        DateTimeOffset? ExitedAt);

    private string RecordsPath(AgentId agentId) => Path.Combine(_root, agentId.Value + ".json");

    private DetachedProcessManager NewManager()
    {
        var manager = new DetachedProcessManager();
        manager.ResolveRecordsPath = RecordsPath;
        return manager;
    }

    private System.Diagnostics.Process Start(string command)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var process = System.Diagnostics.Process.Start(psi)!;
        _started.Add(process);
        return process;
    }

    private List<PersistedRecord> ReadRecords(AgentId agentId)
    {
        var path = RecordsPath(agentId);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<PersistedRecord>>(File.ReadAllText(path)) ?? []
            : [];
    }

    [Fact]
    public async Task Track_PersistsRecord_ExitMarksDead()
    {
        var agent = AgentId.New();
        var manager = NewManager();
        var exits = new List<DetachedExit>();
        manager.OnExit = batch => exits.AddRange(batch);

        using var gate = new WindowsProcessGate();
        var process = Start(gate.Command);
        var pid = process.Id; // до PollExits: менеджер диспозит объект Process
        manager.Track(agent, pid, gate.Command, "log.txt", process);

        var record = Assert.Single(ReadRecords(agent));
        Assert.Equal(pid, record.Pid);
        Assert.True(record.Alive);

        manager.PollExits();
        Assert.Empty(exits);
        gate.Release();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (exits.Count == 0 && DateTime.UtcNow < deadline)
        {
            manager.PollExits();
            await Task.Delay(100);
        }

        manager.PollExits();

        var exit = Assert.Single(exits);
        Assert.Equal(pid, exit.Pid);
        Assert.Equal(0, exit.ExitCode);

        record = Assert.Single(ReadRecords(agent));
        Assert.False(record.Alive);
        Assert.NotNull(record.ExitedAt);
    }

    [Fact]
    public void Track_FiresOnSpawn_WithAgentPidAndCommand()
    {
        var agent = AgentId.New();
        var manager = NewManager();
        var spawns = new List<(AgentId Agent, int Pid, string Command)>();
        manager.OnSpawn = (a, pid, cmd) => spawns.Add((a, pid, cmd));

        var process = Start("ping -n 5 127.0.0.1");
        manager.Track(agent, process.Id, "ping spawn", "log.txt", process);

        var spawn = Assert.Single(spawns);
        Assert.Equal(agent, spawn.Agent);
        Assert.Equal(process.Id, spawn.Pid);
        Assert.Equal("ping spawn", spawn.Command);
    }

    [Fact]
    public void Track_OnSpawnThrows_RecordStillTracked()
    {
        var agent = AgentId.New();
        var manager = NewManager();
        manager.OnSpawn = (_, _, _) => throw new InvalidOperationException("визуализация упала");

        var process = Start("ping -n 5 127.0.0.1");
        manager.Track(agent, process.Id, "ping", "log.txt", process);

        // Колбэк упал — трекинг не должен это заметить.
        var record = Assert.Single(ReadRecords(agent));
        Assert.True(record.Alive);
        Assert.Single(manager.List(agent));
    }

    [Fact]
    public void LoadAgent_DoesNotFireOnSpawn()
    {
        var agent = AgentId.New();
        var process = Start("ping -n 6 127.0.0.1");
        var pid = process.Id;

        var manager1 = NewManager();
        manager1.Track(agent, pid, "ping survivor", "log.txt", process);

        // «Рестарт хоста»: новый менеджер с хуком OnSpawn — перерегистрация
        // переживших процесс не должна пульсировать (процесс заспавнен давно,
        // а не «вот только что»).
        var manager2 = NewManager();
        var spawns = 0;
        manager2.OnSpawn = (_, _, _) => spawns++;
        manager2.LoadAgent(agent);

        Assert.Equal(pid, Assert.Single(manager2.List(agent)).Pid);
        Assert.Equal(0, spawns);
    }

    [Fact]
    public async Task LoadAgent_ReTracksSurvivor_ExitNotifiedAfterRestart()
    {
        var agent = AgentId.New();
        using var gate = new WindowsProcessGate();
        var process = Start(gate.Command);
        var pid = process.Id;

        // «Первая жизнь»: трек и персист.
        var manager1 = NewManager();
        manager1.Track(agent, pid, gate.Command, "log.txt", process);
        Assert.True(ReadRecords(agent).Single().Alive);

        // «Рестарт хоста»: новый менеджер, загрузка реестра агента.
        var manager2 = NewManager();
        var exits = new List<DetachedExit>();
        manager2.OnExit = batch => exits.AddRange(batch);
        manager2.LoadAgent(agent);

        var info = Assert.Single(manager2.List(agent));
        Assert.Equal(pid, info.Pid);

        manager2.PollExits();
        Assert.Empty(exits);
        gate.Release();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (exits.Count == 0 && DateTime.UtcNow < deadline)
        {
            manager2.PollExits();
            await Task.Delay(100);
        }

        manager2.PollExits();

        var exit = Assert.Single(exits);
        Assert.Equal(pid, exit.Pid);
        Assert.True(process.HasExited);
        Assert.Equal(0, process.ExitCode); // У нового менеджера есть только PID.
        Assert.False(Assert.Single(ReadRecords(agent)).Alive);
    }

    [Fact]
    public void LoadAgent_DiedDuringDowntime_ExitFired()
    {
        var agent = AgentId.New();
        var process = Start("cmd /c exit 0");
        process.WaitForExit();
        var pid = process.Id;

        // Записали живым и НЕ поллили — «процесс умер, пока хост стоял».
        var manager1 = NewManager();
        manager1.Track(agent, pid, "doomed", "log.txt", process);

        var manager2 = NewManager();
        var exits = new List<DetachedExit>();
        manager2.OnExit = batch => exits.AddRange(batch);
        manager2.LoadAgent(agent);

        var exit = Assert.Single(exits);
        Assert.Equal(pid, exit.Pid);
        Assert.Equal(-1, exit.ExitCode); // код умершего в простое процесса недоступен
        Assert.Empty(manager2.List(agent));
    }

    [Fact]
    public void LoadAgent_CorruptFile_StartsFresh()
    {
        var agent = AgentId.New();
        File.WriteAllText(RecordsPath(agent), "{ это не json");

        var manager = NewManager();
        manager.LoadAgent(agent); // не бросает
        Assert.Empty(manager.List(agent));

        // Дальнейший Track работает и перезаписывает файл валидными данными.
        var process = Start("cmd /c exit 0");
        manager.Track(agent, process.Id, "cmd", "log.txt", process);
        Assert.NotEmpty(ReadRecords(agent));
    }

    [Fact]
    public void PollExits_Batch_SingleOnExitCall()
    {
        var agent = AgentId.New();
        var manager = NewManager();
        var batches = new List<List<DetachedExit>>();
        manager.OnExit = batch => batches.Add(batch.ToList());

        var p1 = Start("cmd /c exit 0");
        var p2 = Start("cmd /c exit 0");
        p1.WaitForExit();
        p2.WaitForExit();
        manager.Track(agent, p1.Id, "cmd1", "log1", p1);
        manager.Track(agent, p2.Id, "cmd2", "log2", p2);

        manager.PollExits();

        // Оба выхода — ОДНИМ вызовом OnExit (батч, а не по сообщению на процесс).
        var batch = Assert.Single(batches);
        Assert.Equal(2, batch.Count);
    }

    [Fact]
    public void Forget_RemovesEntry_NoNotification_RecordMarkedDead()
    {
        var agent = AgentId.New();
        var manager = NewManager();
        var notified = false;
        manager.OnExit = _ => notified = true;

        var process = Start("ping -n 6 127.0.0.1");
        var pid = process.Id;
        try
        {
            // Forget освобождает переданный Process. Исходный оставляем тесту для уборки.
            using var tracked = System.Diagnostics.Process.GetProcessById(pid);
            manager.Track(agent, pid, "ping forget", "log.txt", tracked);

            manager.Forget(agent, pid, 0);
            Assert.False(process.HasExited);
            Assert.Empty(manager.List(agent));

            manager.PollExits();
            Assert.False(notified);

            var record = Assert.Single(ReadRecords(agent));
            Assert.False(record.Alive);
            Assert.Equal(0, record.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                Assert.True(process.WaitForExit(5_000), $"Не завершился cmd.exe с PID {pid}");
            }
        }
    }

    [Fact]
    public void Records_Capped_KeepAliveAndNewest()
    {
        var agent = AgentId.New();

        // 60 мёртвых записей в файле (потолок менеджера — 50).
        var seed = Enumerable.Range(1, 60).Select(i => new PersistedRecord(
            Pid: 100000 + i,
            Command: $"old-{i}",
            LogPath: "log",
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-60 + i),
            Alive: false,
            ExitCode: 0,
            ExitedAt: DateTimeOffset.UtcNow.AddMinutes(-59 + i))).ToList();
        File.WriteAllText(RecordsPath(agent), JsonSerializer.Serialize(seed));

        var manager = NewManager();
        var process = Start("ping -n 6 127.0.0.1");
        var pid = process.Id;
        manager.Track(agent, pid, "fresh", "log.txt", process);

        var records = ReadRecords(agent);
        Assert.True(records.Count <= 50, $"records: {records.Count}");
        Assert.Contains(records, r => r.Pid == pid && r.Alive);
    }

    [Fact]
    public void Records_Capped_CustomLimitFromSettings()
    {
        // Потолок записей — из настроек (config/tools.json → Shell.MaxDetachedRecords).
        var agent = AgentId.New();
        var limits = new ToolLimitsOptions { Shell = { MaxDetachedRecords = 5 } };
        var manager = new DetachedProcessManager(limits);
        manager.ResolveRecordsPath = RecordsPath;

        var seed = Enumerable.Range(1, 20).Select(i => new PersistedRecord(
            Pid: 100000 + i,
            Command: $"old-{i}",
            LogPath: "log",
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-60 + i),
            Alive: false,
            ExitCode: 0,
            ExitedAt: DateTimeOffset.UtcNow.AddMinutes(-59 + i))).ToList();
        File.WriteAllText(RecordsPath(agent), JsonSerializer.Serialize(seed));

        var process = Start("ping -n 6 127.0.0.1");
        var pid = process.Id;
        manager.Track(agent, pid, "fresh", "log.txt", process);

        var records = ReadRecords(agent);
        Assert.True(records.Count <= 5, $"records: {records.Count}");
        Assert.Contains(records, r => r.Pid == pid && r.Alive);
    }

    // — Страница «Процессы»: ListRecords (живые + вышедшие) и Kill —

    [Fact]
    public void ListRecords_IncludesDeadAndAlive_NewestFirst()
    {
        var agent = AgentId.New();
        var manager = NewManager();

        var dead = Start("cmd /c exit 0");
        dead.WaitForExit();
        var deadPid = dead.Id; // Forget диспозит объект Process
        manager.Track(agent, deadPid, "dead-cmd", "log1", dead);
        manager.Forget(agent, deadPid, 0); // запись помечена мёртвой

        var alive = Start("ping -n 30 127.0.0.1");
        manager.Track(agent, alive.Id, "alive-cmd", "log2", alive);

        var records = manager.ListRecords(agent);
        Assert.Equal(2, records.Count);

        // Свежее — выше: alive трекался после dead.
        Assert.Equal(alive.Id, records[0].Pid);
        Assert.True(records[0].Alive);
        Assert.Equal("alive-cmd", records[0].Command);

        Assert.Equal(deadPid, records[1].Pid);
        Assert.False(records[1].Alive);
        Assert.Equal(0, records[1].ExitCode);
        Assert.NotNull(records[1].ExitedAt);
    }

    [Fact]
    public async Task Kill_TerminatesProcess_ExitReportedByPoll()
    {
        var agent = AgentId.New();
        var manager = NewManager();
        var exits = new List<DetachedExit>();
        manager.OnExit = batch => exits.AddRange(batch);

        var process = Start("ping -n 60 127.0.0.1"); // долго живёт — убиваем
        var pid = process.Id;
        manager.Track(agent, pid, "ping long", "log.txt", process);

        Assert.True(manager.Kill(agent, pid));

        // Выход подхватит поллинг — агент будет уведомлён (честность).
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (exits.Count == 0 && DateTime.UtcNow < deadline)
        {
            manager.PollExits();
            await Task.Delay(100);
        }

        var exit = Assert.Single(exits);
        Assert.Equal(pid, exit.Pid);
        Assert.Empty(manager.List(agent));
    }

    [Fact]
    public void Kill_UnknownPid_ReturnsFalse()
    {
        var manager = NewManager();
        Assert.False(manager.Kill(AgentId.New(), 999999));
    }

    [Fact]
    public void Kill_UntrackedPid_DoesNotKillForeignProcess()
    {
        // PID-reuse защита: процесс жив, но не трекится — убивать по pid
        // нельзя (ОС могла перезанять pid чужому процессу).
        var manager = NewManager();
        var process = Start("ping -n 60 127.0.0.1");

        Assert.False(manager.Kill(AgentId.New(), process.Id));

        process.Refresh();
        Assert.False(process.HasExited); // чужой процесс цел
    }

    [Fact]
    public async Task KillAgent_KillsAllAgentProcesses_NoExitNotification()
    {
        // Удаление проекта: пакетный kill всех процессов агента (хендл + PTY-like
        // без хендла), чужой агент не тронут, OnExit НЕ стреляет (проект удаляется,
        // уведомление агенту бессмысленно — иначе поллинг слал бы нотификации
        // о процессах несуществующего проекта).
        var agent = AgentId.New();
        var other = AgentId.New();
        var manager = NewManager();
        var notified = false;
        manager.OnExit = _ => notified = true;

        var p1 = Start("ping -n 60 127.0.0.1");
        var p2 = Start("ping -n 60 127.0.0.1");
        var p3 = Start("ping -n 60 127.0.0.1");
        var p4 = Start("ping -n 60 127.0.0.1");
        // pid — ДО kill: KillAgent диспозит Process-объекты, которые мы держим.
        var pid1 = p1.Id;
        var pid2 = p2.Id;
        var pid3 = p3.Id;
        var pid4 = p4.Id;
        manager.Track(agent, pid1, "cmd1", "log1", p1);
        manager.Track(agent, pid2, "cmd2", "log2", p2);
        manager.Track(agent, pid3, "pty-like", "log3", process: null);
        manager.Track(other, pid4, "foreign", "log4", p4);

        Assert.Equal(3, manager.KillAgent(agent));

        await WaitForExitAsync(pid1);
        await WaitForExitAsync(pid2);
        await WaitForExitAsync(pid3);

        Assert.Empty(manager.List(agent));
        Assert.Single(manager.List(other)); // чужой агент цел
        Assert.All(ReadRecords(agent), r => Assert.False(r.Alive));

        manager.PollExits();
        Assert.False(notified);
    }

    [Fact]
    public void KillAgent_NoProcesses_ReturnsZero()
    {
        var manager = NewManager();
        Assert.Equal(0, manager.KillAgent(AgentId.New()));
    }

    /// <summary>Ждать смерти процесса по pid (менеджер диспозит свой Process-объект).</summary>
    private static async Task WaitForExitAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var probe = System.Diagnostics.Process.GetProcessById(pid);
                if (probe.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return; // процесса нет — мёртв
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"pid {pid} не завершился");
    }

    [Fact]
    public void Kill_TrackedWithoutHandle_KillsByPid()
    {
        // PTY/re-track: хендла Process нет — Kill пилотируется по pid
        // (со сверкой времени старта) и убивает трекящийся процесс.
        var agent = AgentId.New();
        var manager = NewManager();
        var process = Start("ping -n 60 127.0.0.1");
        manager.Track(agent, process.Id, "pty-like", "log.txt", process: null);

        Assert.True(manager.Kill(agent, process.Id));

        process.WaitForExit();

        // Выход подхватит поллинг (как и в случае с хендлом).
        manager.PollExits();
        Assert.Empty(manager.List(agent));
    }
}