using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.SelfBuild;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

// ── VersionPointer ─────────────────────────────────────────────────────────

public class VersionPointerTests : IDisposable
{
    private readonly string _root = NewRoot("pointer");

    [Fact]
    public void Write_Read_RoundTrip()
    {
        VersionPointer.Write(_root, "20261210-120000-a1b2c3d4");

        Assert.Equal("20261210-120000-a1b2c3d4", VersionPointer.Read(_root));
    }

    [Fact]
    public void Read_Missing_ReturnsNull()
    {
        Assert.Null(VersionPointer.Read(_root));
    }

    [Fact]
    public void Read_Empty_ReturnsNull()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, VersionPointer.PointerFileName), "  \n");

        Assert.Null(VersionPointer.Read(_root));
    }

    public void Dispose() => TryDelete(_root);

    internal static string NewRoot(string prefix) =>
        Path.Combine(Path.GetTempPath(), $"shoggoth_{prefix}_{Guid.NewGuid().ToString("N")[..8]}");

    internal static void TryDelete(string root)
    {
        try { Directory.Delete(root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}

// ── BuildJournal ──────────────────────────────────────────────────────────

public class BuildJournalTests : IDisposable
{
    private readonly string _root = VersionPointerTests.NewRoot("journal");

    [Fact]
    public void Append_Read_InOrder()
    {
        BuildJournal.Append(_root, new BuildJournalEntry { Id = "v1", Status = BuildStatus.Deployed });
        BuildJournal.Append(_root, new BuildJournalEntry { Id = "v2", Status = BuildStatus.FailedTests });

        var entries = BuildJournal.Read(_root);

        Assert.Equal(2, entries.Count);
        Assert.Equal("v1", entries[0].Id);
        Assert.Equal(BuildStatus.FailedTests, entries[1].Status);
    }

    [Fact]
    public void Wire_Format_IsSnakeCase()
    {
        // Пиннинг wire-формата журнала: enum'ы сериализуются snake_case
        // (DomainJson.JsonStringEnumConverter) — старые записи читаются.
        BuildJournal.Append(_root, new BuildJournalEntry { Id = "v1", Status = BuildStatus.FailedBuild });

        var json = File.ReadAllText(Path.Combine(_root, "journal.json"));

        Assert.Contains("\"failed_build\"", json);
    }

    [Fact]
    public void Append_CapsAt50()
    {
        for (var i = 0; i < 55; i++)
        {
            BuildJournal.Append(_root, new BuildJournalEntry { Id = $"v{i}", Status = BuildStatus.Deployed });
        }

        var entries = BuildJournal.Read(_root);

        Assert.Equal(50, entries.Count);
        Assert.Equal("v54", entries[^1].Id); // хвост — свежие
        Assert.Equal("v5", entries[0].Id);
    }

    [Fact]
    public void Read_Corrupt_ReturnsEmpty()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "journal.json"), "{broken");

        Assert.Empty(BuildJournal.Read(_root));
    }

    public void Dispose() => VersionPointerTests.TryDelete(_root);
}

// ── SnapshotCopier ────────────────────────────────────────────────────────

public class SnapshotCopierTests : IDisposable
{
    private readonly string _root = VersionPointerTests.NewRoot("snapshot");

    [Fact]
    public void Snapshot_CopiesSources_SkipsJunk()
    {
        // arrange: псевдо-репозиторий
        WriteFile("src/App/a.cs", "code");
        WriteFile("src/App/bin/x.dll", "junk");
        WriteFile("src/App/obj/y.o", "junk");
        WriteFile("tests/T/t.cs", "test");
        WriteFile("tools/W/w.cs", "tool");
        WriteFile("Shoggoth.slnx", "<Solution />");
        WriteFile("README.md", "# readme");
        WriteFile("run/old/current.txt", "old");
        WriteFile("data/state.json", "{}");

        var snapshot = Path.Combine(_root, "snap", "v1");
        new SnapshotCopier().Snapshot(_root, snapshot);

        // assert: исходники скопированы
        Assert.True(File.Exists(Path.Combine(snapshot, "src/App/a.cs")));
        Assert.True(File.Exists(Path.Combine(snapshot, "tests/T/t.cs")));
        Assert.True(File.Exists(Path.Combine(snapshot, "tools/W/w.cs")));
        Assert.True(File.Exists(Path.Combine(snapshot, "Shoggoth.slnx")));
        Assert.True(File.Exists(Path.Combine(snapshot, "README.md")));

        // assert: мусор пропущен
        Assert.False(Directory.Exists(Path.Combine(snapshot, "src/App/bin")));
        Assert.False(Directory.Exists(Path.Combine(snapshot, "src/App/obj")));
        Assert.False(Directory.Exists(Path.Combine(snapshot, "run")));
        Assert.False(Directory.Exists(Path.Combine(snapshot, "data")));
    }

    private void WriteFile(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose() => VersionPointerTests.TryDelete(_root);
}

// ── WatchdogPolicy ────────────────────────────────────────────────────────

public class WatchdogPolicyTests
{
    [Fact]
    public void Exit42_WithMarker_RestartNewVersion()
    {
        Assert.Equal(WatchdogAction.RestartNewVersion,
            WatchdogPolicy.Decide(42, restartMarker: true, consecutiveCrashes: 0, maxConsecutiveCrashes: 5));
    }

    [Fact]
    public void Exit42_WithoutMarker_RestartSame()
    {
        // маркер потерялся — 42 без маркера трактуем как краш, не как ребилд
        Assert.Equal(WatchdogAction.RestartSameVersion,
            WatchdogPolicy.Decide(42, restartMarker: false, consecutiveCrashes: 1, maxConsecutiveCrashes: 5));
    }

    [Fact]
    public void Crash_BelowMax_RestartSame()
    {
        Assert.Equal(WatchdogAction.RestartSameVersion,
            WatchdogPolicy.Decide(1, restartMarker: false, consecutiveCrashes: 2, maxConsecutiveCrashes: 5));
    }

    [Fact]
    public void Crash_AtMax_GiveUp()
    {
        Assert.Equal(WatchdogAction.GiveUp,
            WatchdogPolicy.Decide(1, restartMarker: false, consecutiveCrashes: 5, maxConsecutiveCrashes: 5));
    }
}

// ── WatchdogLoop ──────────────────────────────────────────────────────────

public class WatchdogLoopTests : IDisposable
{
    private readonly string _root = VersionPointerTests.NewRoot("watchdog");
    private readonly string _runDir;

    public WatchdogLoopTests()
    {
        _runDir = Path.Combine(_root, "run");
        Directory.CreateDirectory(Path.Combine(_runDir, "v1"));
        File.WriteAllText(Path.Combine(_runDir, "v1", "Shoggoth.Host.exe"), "fake exe");
        VersionPointer.Write(_runDir, "v1");
    }

    [Fact]
    public async Task Crashes_GiveUpAfterMax()
    {
        var launches = 0;
        var loop = new WatchdogLoop(
            launch: (_, _) => { launches++; return Task.FromResult(1); },
            runDir: _runDir,
            maxConsecutiveCrashes: 2,
            healthyRun: TimeSpan.FromHours(1), // крахи копятся
            restartDelay: TimeSpan.Zero);

        var result = await loop.RunAsync();

        Assert.Equal(1, result);
        Assert.Equal(2, launches);
    }

    [Fact]
    public async Task RestartNewVersion_DeletesMarker_RereadsPointer()
    {
        File.WriteAllText(Path.Combine(_runDir, RestartRequest.MarkerFileName), "now");
        var launches = 0;
        var loop = new WatchdogLoop(
            launch: (_, _) =>
            {
                launches++;
                if (launches == 2)
                {
                    // имитация ребилда: pointer переключён, версии нет — цикл завершится
                    File.Delete(Path.Combine(_runDir, "v1", "Shoggoth.Host.exe"));
                    VersionPointer.Write(_runDir, "v2-missing");
                }

                return Task.FromResult(launches == 1 ? RestartRequest.ExitCode : 0);
            },
            runDir: _runDir,
            healthyRun: TimeSpan.FromHours(1),
            restartDelay: TimeSpan.Zero);

        var result = await loop.RunAsync();

        Assert.Equal(2, launches);
        Assert.False(File.Exists(Path.Combine(_runDir, RestartRequest.MarkerFileName)));
        Assert.Equal(1, result); // v2-missing exe не найден → нечего запускать
    }

    [Fact]
    public async Task NoPointer_Returns1()
    {
        var loop = new WatchdogLoop(
            launch: (_, _) => Task.FromResult(0),
            runDir: Path.Combine(_root, "empty-run"));

        Assert.Equal(1, await loop.RunAsync());
    }

    [Fact]
    public async Task PointerTraversal_RefusesToLaunch()
    {
        // Defense-in-depth: битый/подменённый current.txt с path traversal
        // не должен заставлять watchdog запустить exe за пределами run/.
        var launches = 0;
        VersionPointer.Write(_runDir, "..\\..\\evil");
        var loop = new WatchdogLoop(
            launch: (_, _) => { launches++; return Task.FromResult(0); },
            runDir: _runDir);

        Assert.Equal(1, await loop.RunAsync());
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task PointerDriveRelative_RefusesToLaunch()
    {
        // Drive-relative имя («C:evil») — Path.Combine считает его корнем и
        // возвращает ЦЕЛИКОМ его: exe ушёл бы за пределы run/ без отсечки «:».
        var launches = 0;
        VersionPointer.Write(_runDir, "C:evil");
        var loop = new WatchdogLoop(
            launch: (_, _) => { launches++; return Task.FromResult(0); },
            runDir: _runDir);

        Assert.Equal(1, await loop.RunAsync());
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task CrashLoop_RollsBackToLastGood()
    {
        // QP SwapService-паттерн: v1 стабильна (прогон > healthyRun), v2 крашится.
        // Хронология: v1(здоров, ребилд→v2) → v2×3 крашей → GiveUp → откат
        // pointer'а на v1 → v1(здоров, «ребилд»→v3-missing) → нечего запускать.
        Directory.CreateDirectory(Path.Combine(_runDir, "v2"));
        File.WriteAllText(Path.Combine(_runDir, "v2", "Shoggoth.Host.exe"), "fake exe");

        var launched = new List<string>();
        var loop = new WatchdogLoop(
            launch: async (exe, _) =>
            {
                var version = Path.GetFileName(Path.GetDirectoryName(exe)!);
                launched.Add(version);
                if (version == "v1")
                {
                    await Task.Delay(250); // здоровый прогон (> healthyRun=100ms)
                    File.WriteAllText(
                        Path.Combine(_runDir, RestartRequest.MarkerFileName), "now");
                    VersionPointer.Write(_runDir, launched.Count == 1 ? "v2" : "v3-missing");
                    return RestartRequest.ExitCode;
                }

                return 1; // краш без следа (< healthyRun)
            },
            runDir: _runDir,
            maxConsecutiveCrashes: 3,
            healthyRun: TimeSpan.FromMilliseconds(100),
            restartDelay: TimeSpan.Zero);

        var result = await loop.RunAsync();

        Assert.Equal(1, result); // v3-missing: exe не найден — нечего запускать
        Assert.Equal(new[] { "v1", "v2", "v2", "v2", "v1" }, launched);
        Assert.Equal(
            "v1",
            File.ReadAllText(Path.Combine(_runDir, LastGoodPointer.FileName)).Trim());
    }

    [Fact]
    public async Task CrashLoop_LastGoodIsCrashingVersion_GivesUp()
    {
        // Откат на саму себя бессмысленен — сдаёмся как раньше.
        File.WriteAllText(Path.Combine(_runDir, LastGoodPointer.FileName), "v1\n");

        var launches = 0;
        var loop = new WatchdogLoop(
            launch: (_, _) => { launches++; return Task.FromResult(1); },
            runDir: _runDir,
            maxConsecutiveCrashes: 2,
            healthyRun: TimeSpan.FromHours(1),
            restartDelay: TimeSpan.Zero);

        Assert.Equal(1, await loop.RunAsync());
        Assert.Equal(2, launches);
        Assert.Equal("v1", VersionPointer.Read(_runDir));
    }

    public void Dispose() => VersionPointerTests.TryDelete(_root);
}

// ── RebuildGate ───────────────────────────────────────────────────────────

public class RebuildGateTests : IDisposable
{
    private readonly string _root = VersionPointerTests.NewRoot("gate");
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public RebuildGateTests()
    {
        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, _kanban, slots, new FileAgentStore(store));
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public void Quiet_AllReported_Ok()
    {
        _supervisor.Spawn("worker", "Worker-1");

        var result = RebuildGate.Check(_supervisor, _kanban);

        Assert.True(result.Ok);
    }

    [Fact]
    public void RunningAgent_Rejected()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.GetSession(id).Agent.State = AgentState.Running;

        var result = RebuildGate.Check(_supervisor, _kanban);

        Assert.False(result.Ok);
        Assert.Contains("Worker-1", result.Reason);
    }

    [Fact]
    public void InProgressTask_Rejected()
    {
        var card = _kanban.Create("Задача");
        _kanban.Move(card.Id, TaskStatus.InProgress, "director");

        var result = RebuildGate.Check(_supervisor, _kanban);

        Assert.False(result.Ok);
        Assert.Contains(card.Id, result.Reason);
    }

    [Fact]
    public void PendingInbox_Rejected()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.Send(id, "Срочно!");

        var result = RebuildGate.Check(_supervisor, _kanban);

        Assert.False(result.Ok);
        Assert.Contains("Worker-1", result.Reason);
    }

    public void Dispose() => VersionPointerTests.TryDelete(_root);
}

// ── RebuildService + RebuildTool ──────────────────────────────────────────

public class RebuildServiceTests : IDisposable
{
    private readonly string _root = VersionPointerTests.NewRoot("rebuild");
    private readonly string _repo;
    private readonly string _runDir;
    private readonly FakeProcessRunner _runner = new();
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;
    private readonly RebuildService _service;

    public RebuildServiceTests()
    {
        _repo = Path.Combine(_root, "repo");
        _runDir = Path.Combine(_root, "run");
        Directory.CreateDirectory(_repo);

        // псевдо-репозиторий для снапшота
        File.WriteAllText(Path.Combine(_repo, "Shoggoth.slnx"), "<Solution />");
        Directory.CreateDirectory(Path.Combine(_repo, "src/App"));
        File.WriteAllText(Path.Combine(_repo, "src/App/a.cs"), "code");

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, _kanban, slots, new FileAgentStore(store));
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });

        _service = new RebuildService(_repo, _runDir, _runner, _supervisor, _kanban);
        _service.TestRetryDelay = TimeSpan.Zero; // пауза ретрая — только в проде
    }

    [Fact]
    public async Task Success_DeploysPointerJournalSnapshot()
    {
        var result = await _service.RebuildAsync();

        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.VersionId);

        // pointer указывает на новую версию
        Assert.Equal(result.VersionId, VersionPointer.Read(_runDir));

        // журнал: deployed
        var journal = BuildJournal.Read(_runDir);
        Assert.Single(journal);
        Assert.Equal(BuildStatus.Deployed, journal[0].Status);

        // снапшот сделан
        Assert.True(Directory.Exists(Path.Combine(_runDir, "snapshots", result.VersionId!, "src/App")));

        // runner вызывал publish и test
        Assert.Contains(_runner.Calls, call => call.Arguments.Contains("publish"));
        Assert.Contains(_runner.Calls, call => call.Arguments.Contains("test"));
    }

    [Fact]
    public async Task BuildFailure_NoPointer_JournalFailedBuild()
    {
        _runner.Responder = arguments =>
            arguments.Contains("publish")
                ? new ProcessResult(false, 1, "", "CS0103: boom")
                : new ProcessResult(true, 0, "", "");

        var result = await _service.RebuildAsync();

        Assert.False(result.Success);
        Assert.Contains("boom", result.Message);
        Assert.Null(VersionPointer.Read(_runDir));
        Assert.Equal(BuildStatus.FailedBuild, Assert.Single(BuildJournal.Read(_runDir)).Status);
    }

    [Fact]
    public async Task TestGateFailure_NoPointer_JournalFailedTests()
    {
        _runner.Responder = arguments =>
            arguments.Contains("test")
                ? new ProcessResult(false, 1, "не пройдено 3", "")
                : new ProcessResult(true, 0, "", "");

        var result = await _service.RebuildAsync();

        Assert.False(result.Success);
        Assert.Null(VersionPointer.Read(_runDir));
        Assert.Equal(BuildStatus.FailedTests, Assert.Single(BuildJournal.Read(_runDir)).Status);
    }

    [Fact]
    public async Task TestGate_Flaky_RetryPasses_Deploys()
    {
        // Порт QP SelfBuildService: «flaky fails once, real fails twice».
        // Первый прогон тест-гейта упал, второй прошёл — версия задеплоена,
        // а результат честно сообщает о повторном прогоне.
        var testRuns = 0;
        _runner.Responder = arguments =>
        {
            if (!arguments.Contains("test"))
            {
                return new ProcessResult(true, 0, "", "");
            }

            testRuns++;
            return testRuns == 1
                ? new ProcessResult(false, 1, "не пройдено 1", "")
                : new ProcessResult(true, 0, "", "");
        };

        var result = await _service.RebuildAsync();

        Assert.True(result.Success, result.Message);
        Assert.Contains("повторного прогона", result.Message);
        Assert.NotNull(VersionPointer.Read(_runDir));
        Assert.Equal(BuildStatus.Deployed, Assert.Single(BuildJournal.Read(_runDir)).Status);
        Assert.Equal(2, testRuns);
    }

    [Fact]
    public async Task TestGate_FailsTwice_NoDeploy_JournalFailedTests()
    {
        // Два провала подряд — реальный провал, не flaky: не деплоим,
        // и ретрай ровно один (больше прогонов не будет).
        var testRuns = 0;
        _runner.Responder = arguments =>
        {
            if (!arguments.Contains("test"))
            {
                return new ProcessResult(true, 0, "", "");
            }

            testRuns++;
            return new ProcessResult(false, 1, "не пройдено 3", "");
        };

        var result = await _service.RebuildAsync();

        Assert.False(result.Success);
        Assert.Null(VersionPointer.Read(_runDir));
        Assert.Equal(BuildStatus.FailedTests, Assert.Single(BuildJournal.Read(_runDir)).Status);
        Assert.Equal(2, testRuns);
    }

    [Fact]
    public async Task GateNotQuiet_NothingRuns()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.GetSession(id).Agent.State = AgentState.Running;

        var result = await _service.RebuildAsync();

        Assert.False(result.Success);
        Assert.Empty(_runner.Calls); // ни publish, ни test
        Assert.Null(VersionPointer.Read(_runDir));
    }

    [Fact]
    public async Task ManualMode_NoSupervisor_NoGateCheck()
    {
        // Ручной ребилд (лаунчер): супервайзера нет — квота тишины не проверяется.
        var service = new RebuildService(
            _repo, Path.Combine(_root, "run-manual"), _runner);

        var result = await service.RebuildAsync();

        Assert.True(result.Success, result.Message);
    }

    [Fact]
    public async Task Prune_KeepsRecentVersions_DropsOlder()
    {
        // Старые каталоги версий (id — таймстампы, лексикографически хронологичны).
        var old1 = "20260101-000000-aaaaaaaa";
        var old2 = "20260102-000000-bbbbbbbb";
        Directory.CreateDirectory(Path.Combine(_runDir, old1));
        Directory.CreateDirectory(Path.Combine(_runDir, old2));

        // keepVersions=1: после ребилда остаётся только свежая версия (old2);
        // pointer указывает на newId (каталога у неё нет — runner фейковый).
        var service = new RebuildService(
            _repo, _runDir, _runner, _supervisor, _kanban, keepVersions: 1);

        var result = await service.RebuildAsync();

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(Path.Combine(_runDir, old1)), "старейшая версия не вычищена");
        Assert.True(Directory.Exists(Path.Combine(_runDir, old2)), "свежая версия сохранена");
    }

    [Fact]
    public async Task Prune_FailedRebuild_KeepsActiveVersion()
    {
        // Ребилд упал: pointer остался на old1 — её вычищать нельзя даже
        // при переполнении лимита (откат на старую версию + неудачный ребилд).
        var old1 = "20260101-000000-aaaaaaaa"; // активна (pointer)
        var old2 = "20260102-000000-bbbbbbbb"; // вычищается
        var old3 = "20260103-000000-cccccccc"; // сохраняется (свежая из кандидатов)
        Directory.CreateDirectory(Path.Combine(_runDir, old1));
        Directory.CreateDirectory(Path.Combine(_runDir, old2));
        Directory.CreateDirectory(Path.Combine(_runDir, old3));
        VersionPointer.Write(_runDir, old1);

        _runner.Responder = arguments =>
            arguments.Contains("publish")
                ? new ProcessResult(false, 1, "", "boom")
                : new ProcessResult(true, 0, "", "");

        var service = new RebuildService(
            _repo, _runDir, _runner, _supervisor, _kanban, keepVersions: 1);

        var result = await service.RebuildAsync();

        Assert.False(result.Success);
        Assert.True(Directory.Exists(Path.Combine(_runDir, old1)), "активная версия (pointer) выжила");
        Assert.False(Directory.Exists(Path.Combine(_runDir, old2)), "неактивная старая вычищена");
        Assert.True(Directory.Exists(Path.Combine(_runDir, old3)), "свежая кандидатка сохранена");
    }

    [Fact]
    public async Task Prune_Snapshots_KeepsRecent()
    {
        var snapshotsDir = Path.Combine(_runDir, "snapshots");
        Directory.CreateDirectory(snapshotsDir);
        Directory.CreateDirectory(Path.Combine(snapshotsDir, "20260101-000000-aaaaaaaa"));
        Directory.CreateDirectory(Path.Combine(snapshotsDir, "20260102-000000-bbbbbbbb"));

        var service = new RebuildService(
            _repo, _runDir, _runner, _supervisor, _kanban, keepVersions: 2);

        var result = await service.RebuildAsync();

        Assert.True(result.Success, result.Message);
        // Снапшоты: два старых + новый = 3, храним 2 → старейший выпал.
        Assert.False(Directory.Exists(Path.Combine(snapshotsDir, "20260101-000000-aaaaaaaa")));
        Assert.True(Directory.Exists(Path.Combine(snapshotsDir, result.VersionId!)));
    }

    [Fact]
    public async Task RebuildTool_Failure_ReturnsError()
    {
        // Гейт не тихий: агент работает → ребилд отклонён, до RestartRequest не доходим.
        // (Иначе tool без hook'а вызвал бы Environment.Exit и убил тест-хост.)
        var id = _supervisor.Spawn("worker", "Worker-1");
        _supervisor.GetSession(id).Agent.State = AgentState.Running;

        var tool = new RebuildTool(_service);
        var result = await tool.ExecuteAsync("{}", NewContext());

        Assert.StartsWith("Error", result);
    }

    [Fact]
    public async Task RebuildTool_Success_CallsRestartHook()
    {
        string? restartedVersion = null;
        var tool = new RebuildTool(_service, version => restartedVersion = version);

        var result = await tool.ExecuteAsync("{}", NewContext());

        Assert.Contains("пересобран", result);
        Assert.NotNull(restartedVersion);
        Assert.Equal(VersionPointer.Read(_runDir), restartedVersion);
    }

    [Fact]
    public async Task RebuildTool_NoHook_GracefulRestart_RequestRaised()
    {
        // D-9 (волна 4): тулза без hook'а больше не убивает процесс
        // Environment.Exit'ом — она поднимает запрос рестарта (хост
        // останавливается штатно и выходит с кодом 42).
        var raised = 0;
        void Handler() => raised++;
        RestartRequest.Requested += Handler;
        try
        {
            var tool = new RebuildTool(_service);
            var result = await tool.ExecuteAsync("{}", NewContext());

            Assert.Contains("пересобран", result);
            Assert.Contains("рестарт", result);
            Assert.Equal(1, raised);
            Assert.True(File.Exists(Path.Combine(_runDir, RestartRequest.MarkerFileName)));
        }
        finally
        {
            RestartRequest.Requested -= Handler;
        }
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    public void Dispose() => VersionPointerTests.TryDelete(_root);

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public List<(string Executable, IReadOnlyList<string> Arguments)> Calls { get; } = [];

        public Func<IReadOnlyList<string>, ProcessResult>? Responder { get; set; }

        public Task<ProcessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            CancellationToken cancellationToken = default,
            int timeoutSeconds = 600)
        {
            Calls.Add((executable, arguments));
            return Task.FromResult(Responder?.Invoke(arguments) ?? new ProcessResult(true, 0, "", ""));
        }
    }
}