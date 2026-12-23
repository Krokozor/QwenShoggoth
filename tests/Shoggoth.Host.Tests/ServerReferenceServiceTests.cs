using System.Text.Json;
using Shoggoth.Core.Background;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Slots;
using Shoggoth.Host;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// ServerReferenceService: «забыть сервер» чистит его из всех списков разом.
/// Здесь — механизм регистрации cleanup'ов (RegisterCleanup), миграция чистки
/// белых списков фоновых джоб на этот механизм и глобальные приоритеты
/// серверов (write-through в файл). Пины агентов/профилей требуют живого
/// супервайзера и покрываются интеграционно.
/// </summary>
public class ServerReferenceServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qs-srs-" + Guid.NewGuid().ToString("N"));

    private ConfigPaths Paths() => new(
        RepoRoot: _dir,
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
        RoslynFile: Path.Combine(_dir, "roslyn.json"),
        ServerPreferenceFile: Path.Combine(_dir, "server-preference.json"),
        ServerStatesFile: Path.Combine(_dir, "server-states.json"),
        ToolbarFile: Path.Combine(_dir, "toolbar.json"));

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

    [Fact]
    public void Forget_RemovesServerFromGlobalPreference_AndPersists()
    {
        var preference = new ServerPreferenceOptions
        {
            AllowedEndpoints = ["server-x", "server-y"],
        };
        var service = new ServerReferenceService(
            new ProjectRegistry(new EmptyProjectStore(), _ => throw new InvalidOperationException()),
            new BackgroundJobOptions(),
            Paths(),
            preference);

        service.Forget("server-x");

        Assert.Equal(["server-y"], preference.AllowedEndpoints);
        // Write-through: файл не должен хранить забытый Id — иначе сервер
        // воскресал бы из server-preference.json после рестарта.
        var saved = JsonSerializer.Deserialize<ServerPreferenceOptions>(
            File.ReadAllText(Paths().ServerPreferenceFile), JsonFileStore.Options);
        Assert.Equal(["server-y"], saved!.AllowedEndpoints);
    }

    [Fact]
    public void Forget_LastGlobalServer_ClearsSoftGlobal_AndPersists()
    {
        var preference = new ServerPreferenceOptions
        {
            AllowedEndpoints = ["server-x"],
            SoftGlobal = true,
        };
        var service = new ServerReferenceService(
            new ProjectRegistry(new EmptyProjectStore(), _ => throw new InvalidOperationException()),
            new BackgroundJobOptions(),
            Paths(),
            preference);

        service.Forget("server-x");

        Assert.Empty(preference.AllowedEndpoints);
        Assert.False(preference.SoftGlobal);
        var saved = JsonSerializer.Deserialize<ServerPreferenceOptions>(
            File.ReadAllText(Paths().ServerPreferenceFile), JsonFileStore.Options);
        Assert.Empty(saved!.AllowedEndpoints);
        Assert.False(saved.SoftGlobal);
    }

    [Fact]
    public void Forget_OneOfSeveralGlobalServers_KeepsSoftGlobal()
    {
        var preference = new ServerPreferenceOptions
        {
            AllowedEndpoints = ["server-x", "server-y"],
            SoftGlobal = true,
        };
        var service = new ServerReferenceService(
            new ProjectRegistry(new EmptyProjectStore(), _ => throw new InvalidOperationException()),
            new BackgroundJobOptions(),
            Paths(),
            preference);

        service.Forget("server-x");

        Assert.Equal(["server-y"], preference.AllowedEndpoints);
        Assert.True(preference.SoftGlobal);
    }

    [Fact]
    public void Forget_AfterWriteFailure_RetryPersistsRemoval()
    {
        // issue #132: при сбое записи (IOException) память откатывается, и
        // повторный Forget персистит удаление. Без отката Remove уже вернул бы
        // false, сохранение пропускалось — и сервер оставался в дисковом списке
        // приоритетов (расхождение памяти и диска).
        var preference = new ServerPreferenceOptions
        {
            AllowedEndpoints = ["server-x", "server-y"],
            SoftGlobal = true,
        };
        var service = new ServerReferenceService(
            new ProjectRegistry(new EmptyProjectStore(), _ => throw new InvalidOperationException()),
            new BackgroundJobOptions(),
            Paths(),
            preference);

        // Файл должен существовать, чтобы AtomicFile.Replace целился в него и
        // блокировка срабатывала.
        ServerPreferenceStore.Save(Paths().ServerPreferenceFile, preference);

        // Заблокировать запись в файл — сохранение первого Forget падает.
        using (new FileStream(Paths().ServerPreferenceFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => service.Forget("server-x"));
        }

        // Повтор после разблокировки: сервер исчезает из памяти и с диска.
        service.Forget("server-x");

        Assert.Equal(["server-y"], preference.AllowedEndpoints);
        var saved = JsonSerializer.Deserialize<ServerPreferenceOptions>(
            File.ReadAllText(Paths().ServerPreferenceFile), JsonFileStore.Options);
        Assert.Equal(["server-y"], saved!.AllowedEndpoints);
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