using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Browser;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Тулза browser_config (аудит 2026-12-23 #146/#147/#149): атомарность
/// частичных патчей, поведение на битом browser.json и честность ответа о
/// том, когда изменения применяются.
/// </summary>
public class BrowserConfigToolTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_browsertool_" + Guid.NewGuid().ToString("N")[..8]);

    private string ConfigFile => Path.Combine(_root, "browser.json");

    public BrowserConfigToolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>Файловое хранилище, повторяющее BrowserConfigStoreAdapter из Host.</summary>
    private sealed class FileBackedStore(string path) : IBrowserConfigStore
    {
        public BrowserConfig Load() => BrowserConfigStore.Load(path);

        public void Save(BrowserConfig config) => BrowserConfigStore.Save(path, config);

        public void Update(Action<BrowserConfig> mutate) => BrowserConfigStore.Update(path, mutate);
    }

    private static ToolContext Ctx() => new() { AgentId = AgentId.New() };

    private static string Set(string patch) =>
        JsonSerializer.Serialize(new { action = "set", patch });

    [Fact]
    public async Task Set_MissingFile_CreatesConfig()
    {
        // #147: файла нет — частичный патч создаёт новую конфигурацию из дефолтов.
        var tool = new BrowserConfigTool(new FileBackedStore(ConfigFile));

        var result = await tool.ExecuteAsync(Set("""{"ViewportWidth":1701}"""), Ctx());

        Assert.DoesNotContain("Error:", result);
        var config = BrowserConfigStore.Load(ConfigFile);
        Assert.Equal(1701, config.ViewportWidth);
    }

    [Fact]
    public async Task Set_BrokenFile_ReturnsErrorAndKeepsFile()
    {
        // #147 end-to-end: битый browser.json (MaxPages строкой) — частичный
        // патч возвращает ошибку и НЕ трогает файл (ни дефолтами не затирает,
        // ни соседние поля не теряет).
        Directory.CreateDirectory(_root);
        const string broken = """{"Headless":true,"ViewportWidth":900,"Locale":"de-DE","MaxPages":"8"}""";
        File.WriteAllText(ConfigFile, broken);
        var tool = new BrowserConfigTool(new FileBackedStore(ConfigFile));

        var result = await tool.ExecuteAsync(Set("""{"ViewportWidth":1701}"""), Ctx());

        Assert.StartsWith("Error:", result);
        Assert.Equal(broken, File.ReadAllText(ConfigFile));
    }

    [Fact]
    public async Task Set_RepairedFile_PartialPatchKeepsNeighbours()
    {
        // #147: после исправления MaxPages тот же патч проходит и сохраняет
        // соседние поля.
        Directory.CreateDirectory(_root);
        File.WriteAllText(ConfigFile, """{"Headless":true,"ViewportWidth":900,"Locale":"de-DE","MaxPages":8}""");
        var tool = new BrowserConfigTool(new FileBackedStore(ConfigFile));

        var result = await tool.ExecuteAsync(Set("""{"ViewportWidth":1701}"""), Ctx());

        Assert.DoesNotContain("Error:", result);
        var config = BrowserConfigStore.Load(ConfigFile);
        Assert.Equal(1701, config.ViewportWidth);
        Assert.True(config.Headless);
        Assert.Equal("de-DE", config.Locale);
    }

    [Fact]
    public async Task Set_ConcurrentPatches_BothSurvive()
    {
        // #146 end-to-end: два параллельных set с разными полями — обе правки
        // выживают (чтение+мутация+запись в одной операции хранилища).
        BrowserConfigStore.Save(ConfigFile, new BrowserConfig { ViewportWidth = 900, Locale = "de-DE" });
        var tool = new BrowserConfigTool(new FileBackedStore(ConfigFile));

        var start = new Barrier(2);
        var tasks = new[]
        {
            Task.Run(async () =>
            {
                start.SignalAndWait();
                return await tool.ExecuteAsync(Set("""{"ViewportWidth":1701}"""), Ctx());
            }),
            Task.Run(async () =>
            {
                start.SignalAndWait();
                return await tool.ExecuteAsync(Set("""{"Locale":"fr-FR"}"""), Ctx());
            }),
        };
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.DoesNotContain("Error:", r));
        var config = BrowserConfigStore.Load(ConfigFile);
        Assert.Equal(1701, config.ViewportWidth);
        Assert.Equal("fr-FR", config.Locale);
    }

    [Fact]
    public async Task Set_SuccessMessage_DoesNotPromiseNextBrowserStart()
    {
        // #149: хаб кэширует конфиг в конструкторе — ответ не должен обещать
        // применение «при следующем запуске браузера»; параметры запуска
        // требуют рестарта Host, watch-настройки перечитываются на каждом тике.
        var tool = new BrowserConfigTool(new FileBackedStore(ConfigFile));

        var result = await tool.ExecuteAsync(Set("""{"ViewportWidth":1701}"""), Ctx());

        Assert.DoesNotContain("при следующем запуске браузера", result);
        Assert.Contains("рестарта хоста", result);
    }
}