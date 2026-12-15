using Shoggoth.Core.Background;
using Shoggoth.Core.Projects;
using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// ServerReferenceService: «забыть сервер» чистит его из всех списков разом.
/// Здесь — механизм регистрации cleanup'ов (RegisterCleanup) и миграция чистки
/// белых списков фоновых джоб на этот механизм. Пины агентов/профилей и
/// воркфлоу требуют живого супервайзера/диска и покрываются интеграционно.
/// </summary>
public class ServerReferenceServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qs-srs-" + Guid.NewGuid().ToString("N"));

    private ConfigPaths Paths() => new(
        ConfigDirectory: _dir,
        ProfilesDirectory: Path.Combine(_dir, "profiles"),
        ServersFile: Path.Combine(_dir, "servers.json"),
        ReposFile: Path.Combine(_dir, "repos.json"),
        ToolsFile: Path.Combine(_dir, "tools.json"),
        DataDirectory: Path.Combine(_dir, "data"),
        BackgroundFile: Path.Combine(_dir, "background.json"),
        SettingsFile: Path.Combine(_dir, "settings.json"),
        McpFile: Path.Combine(_dir, "mcp.json"),
        BrowserFile: Path.Combine(_dir, "browser.json"),
        RoslynFile: Path.Combine(_dir, "roslyn.json"));

    private ServerReferenceService NewService(BackgroundJobOptions background) =>
        new(new ProjectRegistry(new EmptyProjectStore(), _ => throw new InvalidOperationException()),
            background,
            Paths());

    [Fact]
    public void Forget_RunsRegisteredCleanup()
    {
        var service = NewService(new BackgroundJobOptions());
        string? seen = null;
        service.RegisterCleanup(id => seen = id);

        service.Forget("server-x");

        Assert.Equal("server-x", seen);
    }

    [Fact]
    public void Forget_RunsAllRegisteredCleanups()
    {
        var service = NewService(new BackgroundJobOptions());
        var seen = new List<string>();
        service.RegisterCleanup(id => seen.Add("a:" + id));
        service.RegisterCleanup(id => seen.Add("b:" + id));

        service.Forget("server-x");

        Assert.Equal(["a:server-x", "b:server-x"], seen);
    }

    [Fact]
    public void Forget_RemovesServerFromBackgroundWhitelists()
    {
        var background = new BackgroundJobOptions();
        background.GetOrAddType("test").AllowedEndpoints = ["server-x", "server-y"];
        var service = NewService(background);

        service.Forget("server-x");

        Assert.Equal(["server-y"], background.GetOrAddType("test").AllowedEndpoints);
    }

    /// <summary>Пустой store: Active в реестре остаётся null — чистка пинов агентов/профилей пропускается.</summary>
    private sealed class EmptyProjectStore : IProjectStore
    {
        public IReadOnlyList<Project> LoadAll() => [];
        public Project? Find(string projectId) => null;
        public void Save(Project project) { }
        public bool Delete(string projectId) => false;
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}