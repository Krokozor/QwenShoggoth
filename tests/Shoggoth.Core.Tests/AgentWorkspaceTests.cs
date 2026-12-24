using Shoggoth.Core.Agents;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Иерархия агентов (UI_PLAN §B2): кто кого заспавнил, персист и восстановление.
/// </summary>
public class AgentHierarchyTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-hier-{Guid.NewGuid():N}");
    private readonly JsonFileStore _store;
    private readonly FileAgentStore _agentStore;
    private readonly AgentSupervisor _supervisor;

    public AgentHierarchyTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_store);
        _events = new FileEventLog(_store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(_tools, _events, slots, _agentStore);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Ты — директор.",
        });
    }

    private readonly InMemoryToolRegistry _tools = new();
    private readonly FileEventLog _events;

    [Fact]
    public void Spawn_WithParent_PersistedAndRestored()
    {
        // Иерархия спавна (DESIGN §4.6): родитель — директор (спавнит любого),
        // ребёнок — воркер. worker→worker запрещён ролью.
        var director = _supervisor.Spawn("director", "Дир");
        var worker = _supervisor.Spawn("worker", "Воркер", spawnedBy: director);

        Assert.Equal(director, _supervisor.GetSession(worker).Agent.SpawnedBy);

        var record = _agentStore.LoadState(worker.Value);
        Assert.NotNull(record);
        Assert.Equal(director.Value, record!.SpawnedBy);

        // Восстановление в новый супервайзер.
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var restored = new AgentSupervisor(_tools, _events, slots, _agentStore);
        restored.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        restored.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Ты — директор.",
        });
        restored.RestoreSessions();

        Assert.Equal(director, restored.GetSession(worker).Agent.SpawnedBy);
    }

    [Fact]
    public void Spawn_WithoutParent_Root()
    {
        var id = _supervisor.Spawn("worker", "Корень");
        Assert.Null(_supervisor.GetSession(id).Agent.SpawnedBy);
        Assert.Null(_agentStore.LoadState(id.Value)!.SpawnedBy);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}

/// <summary>
/// Файлы агента (UI_PLAN §B4): песочница, бинарники, лимиты.
/// </summary>
public class AgentFileServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-files-{Guid.NewGuid():N}");
    private string _workDir; // #123: корень проекта (мутабельно — drive-root тест)
    private readonly string _dataRoot;
    private readonly AgentSupervisor _supervisor;
    private readonly AgentFileService _files;
    private readonly AgentId _agentId;

    public AgentFileServiceTests()
    {
        Directory.CreateDirectory(_root);
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_workDir);
        File.WriteAllText(Path.Combine(_workDir, "a.txt"), "привет");
        Directory.CreateDirectory(Path.Combine(_workDir, ".git"));
        File.WriteAllText(Path.Combine(_workDir, ".git", "config"), "x");
        Directory.CreateDirectory(Path.Combine(_workDir, "bin"));
        File.WriteAllText(Path.Combine(_workDir, "bin", "x.dll"), "y");

        var store = new JsonFileStore(Path.Combine(_root, "data"));
        var events = new FileEventLog(store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, slots, new FileAgentStore(store),
            projectWorkDir: () => _workDir);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "x",
        });
        _agentId = _supervisor.Spawn("worker", "W");
        _files = new AgentFileService(_supervisor, new FileAgentStore(store));
        _dataRoot = Path.Combine(_root, "data", "agents", _agentId.Value);
    }

    [Fact]
    public void List_ReturnsFiles_SkipsJunkDirs()
    {
        var files = _files.List(_agentId);
        Assert.Contains("a.txt", files);
        Assert.DoesNotContain(files, f => f.Contains(".git"));
        Assert.DoesNotContain(files, f => f.Contains("bin"));
    }

    [Fact]
    public void Read_ExistingFile_ReturnsContent()
    {
        var (ok, content, error) = _files.Read(_agentId, "a.txt");
        Assert.True(ok, error);
        Assert.Equal("привет", content);
    }

    [Fact]
    public void Read_Traversal_Rejected()
    {
        var (ok, _, error) = _files.Read(_agentId, "..\\..\\Windows\\win.ini");
        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public void Read_BinaryFile_Rejected()
    {
        var bytes = new byte[] { 1, 2, 0, 3, 4 };
        File.WriteAllBytes(Path.Combine(_workDir, "blob.bin"), bytes);

        var (ok, _, error) = _files.Read(_agentId, "blob.bin");
        Assert.False(ok);
        Assert.Contains("Бинарный", error);
    }

    [Fact]
    public void Read_MissingFile_Error()
    {
        var (ok, _, error) = _files.Read(_agentId, "nope.txt");
        Assert.False(ok);
        Assert.Contains("не найден", error);
    }

    [Fact]
    public void Read_DriveRootWorkDir_FileAccessible()
    {
        // Аудит 2026-12-23 #1: GetFullPath("V:\") сохраняет трейлинг-сепаратор —
        // префикс «V:\\» отклонял бы все относительные пути (тот же дефект,
        // что починен в ToolPaths, W5-12).
        var driveRoot = Path.GetPathRoot(Path.GetTempPath());
        Assert.False(string.IsNullOrEmpty(driveRoot));
        var probe = Path.Combine(driveRoot!, "shoggoth-files-probe-"
            + Guid.NewGuid().ToString("N")[..8] + ".txt");
        try
        {
            File.WriteAllText(probe, "корень диска");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // нет права записи в корень диска — логику покрывает IsInsideRoot-тест
        }

        try
        {
            _workDir = driveRoot;
            var (ok, content, error) = _files.Read(_agentId, Path.GetFileName(probe));
            Assert.True(ok, error);
            Assert.Equal("корень диска", content);
        }
        finally
        {
            File.Delete(probe);
        }
    }

    [Fact]
    public void IsInsideRoot_DriveRoot_NoDoubleSeparator()
    {
        // Аудит 2026-12-23 #1 (W5-12 в ToolPaths): префикс строится от корня
        // без трейлинг-сепаратора — иначе «V:\» + «\» дало бы «V:\\», и все
        // относительные пути отклонялись бы (включая легальные внутри диска).
        Assert.True(AgentFileService.IsInsideRoot(@"V:\foo.txt", @"V:\"));
        Assert.True(AgentFileService.IsInsideRoot(@"V:\work\a.txt", @"V:\work\"));
        Assert.False(AgentFileService.IsInsideRoot(@"V:\other\a.txt", @"V:\work\"));
        Assert.False(AgentFileService.IsInsideRoot(@"C:\foo.txt", @"V:\"));
    }

    [Fact]
    public void ResolveRoot_NoProjectRoot_Null()
    {
        // #123: per-agent WorkDir убрана, единственный источник корня — папка
        // проекта. У проекта нет папки → ResolveRoot null, список файлов пуст
        // (молчаливого фолбэка в корень харнесса нет — урок KANBAN_V2 §471).
        var jsonStore = new JsonFileStore(Path.Combine(_root, "data-noroot"));
        var agentStore = new FileAgentStore(jsonStore);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), new FileEventLog(jsonStore), slots, agentStore);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker", SystemPrompt = "x" });
        var id = supervisor.Spawn("worker", "БезКорня");
        var files = new AgentFileService(supervisor, agentStore);
        Assert.Null(files.ResolveRoot(id));
        Assert.Empty(files.List(id));
    }

    // — ReadDataFile: логи detach-процессов (страница «Процессы») —

    [Fact]
    public void ReadDataFile_InsideAgentDir_ReturnsContent()
    {
        var detach = Path.Combine(_dataRoot, "detach");
        Directory.CreateDirectory(detach);
        var log = Path.Combine(detach, "test.log");
        File.WriteAllText(log, "строка лога");

        var (ok, content, error) = _files.ReadDataFile(_agentId, log);
        Assert.True(ok, error);
        Assert.Equal("строка лога", content);
    }

    [Fact]
    public void ReadDataFile_OutsideAgentDir_Rejected()
    {
        var outside = Path.Combine(_root, "secret.txt");
        File.WriteAllText(outside, "x");

        var (ok, _, error) = _files.ReadDataFile(_agentId, outside);
        Assert.False(ok);
        Assert.Contains("вне", error);
    }

    [Fact]
    public void ReadDataFile_TraversalToParent_Rejected()
    {
        var detach = Path.Combine(_dataRoot, "detach");
        Directory.CreateDirectory(detach);
        var traversal = Path.Combine(detach, "..", "..", "state.json");

        var (ok, _, error) = _files.ReadDataFile(_agentId, traversal);
        Assert.False(ok);
        Assert.Contains("вне", error);
    }

    [Fact]
    public void ReadDataFile_LargeFile_ReturnsTailWithNote()
    {
        var detach = Path.Combine(_dataRoot, "detach");
        Directory.CreateDirectory(detach);
        var log = Path.Combine(detach, "big.log");
        File.WriteAllText(log, new string('A', 70 * 1024) + "TAIL");

        var (ok, content, error) = _files.ReadDataFile(_agentId, log);
        Assert.True(ok, error);
        Assert.Contains("TAIL", content); // хвост — с конца файла
        Assert.Contains("хвост файла", content); // честная пометка усечения
        Assert.True(content.Length < 70 * 1024);
    }

    [Fact]
    public void ReadDataFile_MissingFile_Error()
    {
        var (ok, _, error) = _files.ReadDataFile(_agentId, Path.Combine(_dataRoot, "нет.log"));
        Assert.False(ok);
        Assert.Contains("не найден", error);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}