using Shoggoth.Core.Browser;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// config/browser.json (BROWSER.md §4.5): политика McpConfigStore — отсутствующий
/// или битый файл не роняет хост, дефолты + предупреждение; round-trip Save/Load.
/// </summary>
public class BrowserConfigStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_browsercfg_" + Guid.NewGuid().ToString("N")[..8]);

    private string ConfigFile => Path.Combine(_root, "browser.json");

    public BrowserConfigStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void Load_MissingFile_Defaults()
    {
        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.True(config.Enabled);
        Assert.False(config.Headless); // headed по умолчанию (решение §1.9)
        Assert.Equal("browser-profile", config.UserDataDir);
        Assert.Equal(1280, config.ViewportWidth);
        Assert.Equal(800, config.ViewportHeight);
        Assert.Equal(0, config.PageIdleTimeoutMinutes);
    }

    [Fact]
    public void Load_BrokenJson_DefaultsWithWarning()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(ConfigFile, "{ это не json");
        var warnings = new List<string>();

        var config = BrowserConfigStore.Load(ConfigFile, warnings.Add);

        Assert.True(config.Enabled);
        var warning = Assert.Single(warnings);
        Assert.Contains("browser.json", warning);
        Assert.Contains("битый JSON", warning);
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        var config = new BrowserConfig
        {
            Enabled = true,
            Headless = true,
            Channel = "msedge",
            UserDataDir = "my-profile",
            ViewportWidth = 1920,
            ViewportHeight = 1080,
            PageIdleTimeoutMinutes = 15,
            MaxPages = 8,
            OperationTimeoutSeconds = 45,
            WatchIntervalSeconds = 120,
            WatchCooldownSeconds = 600,
        };
        BrowserConfigStore.Save(ConfigFile, config);

        var loaded = BrowserConfigStore.Load(ConfigFile);

        Assert.True(loaded.Headless);
        Assert.Equal("msedge", loaded.Channel);
        Assert.Equal("my-profile", loaded.UserDataDir);
        Assert.Equal(1920, loaded.ViewportWidth);
        Assert.Equal(1080, loaded.ViewportHeight);
        Assert.Equal(15, loaded.PageIdleTimeoutMinutes);
        Assert.Equal(8, loaded.MaxPages);
        Assert.Equal(45, loaded.OperationTimeoutSeconds);
        Assert.Equal(120, loaded.WatchIntervalSeconds);
        Assert.Equal(600, loaded.WatchCooldownSeconds);
    }

    [Fact]
    public void Load_Defaults_WatchEnabled()
    {
        // Детект изменений включён по умолчанию (60 с) — фичи волны 4 должны
        // работать сразу, без настройки.
        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.Equal(60, config.WatchIntervalSeconds);
        Assert.Equal(300, config.WatchCooldownSeconds);
    }

    [Fact]
    public void Load_SanitizesJunk()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(ConfigFile, """
        {
          "viewportWidth": 10,
          "viewportHeight": -5,
          "maxPages": 0,
          "operationTimeoutSeconds": 99999,
          "pageIdleTimeoutMinutes": -3,
          "watchIntervalSeconds": -1,
          "watchCooldownSeconds": 999999
        }
        """);

        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.Equal(320, config.ViewportWidth);
        Assert.Equal(240, config.ViewportHeight);
        Assert.Equal(1, config.MaxPages);
        Assert.Equal(300, config.OperationTimeoutSeconds);
        Assert.Equal(0, config.PageIdleTimeoutMinutes);
        Assert.Equal(0, config.WatchIntervalSeconds);
        Assert.Equal(86400, config.WatchCooldownSeconds);
    }

    [Fact]
    public void Load_EmptyUserDataDir_Defaults()
    {
        // Пустой путь — профиль Chromium оказался бы в корне data-каталога.
        Directory.CreateDirectory(_root);
        File.WriteAllText(ConfigFile, """{ "userDataDir": "   " }""");

        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.Equal("browser-profile", config.UserDataDir);
    }

    [Fact]
    public void Load_NullScreencast_RestoresDefaults_NotThrow()
    {
        // Аудит 2026-12-23 #148: явный null в JSON («screencast»:null) перекрывает
        // initializer свойства — Screencast.Sanitize() бросил бы NullReferenceException,
        // а catch в Load его не ловит (только Json/IO/Unauthorized) → падение
        // инициализации Host. Теперь дефолт восстанавливается, соседние значения
        // сохраняются.
        Directory.CreateDirectory(_root);
        File.WriteAllText(ConfigFile, """{"screencast":null,"viewportWidth":1701}""");

        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.NotNull(config.Screencast);
        Assert.Equal(1701, config.ViewportWidth); // соседнее значение сохранено
    }

    // ── Update: атомарное частичное обновление (аудит #146/#147) ────────────

    [Fact]
    public void Update_MissingFile_CreatesConfigWithPatch()
    {
        // #147: файла нет — Update создаёт новую конфигурацию из дефолтов.
        BrowserConfigStore.Update(ConfigFile, c => c.ViewportWidth = 1701);

        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.Equal(1701, config.ViewportWidth);
    }

    [Fact]
    public void Update_BrokenFile_ThrowsAndPreservesBytes()
    {
        // #147: существующий файл с неверным типом поля (MaxPages строкой —
        // DomainJson не читает числа из строк) → Update бросает исключение,
        // файл сохраняется байт-в-байт для ручного исправления.
        Directory.CreateDirectory(_root);
        const string broken = """{"Headless":true,"ViewportWidth":900,"Locale":"de-DE","MaxPages":"8"}""";
        File.WriteAllText(ConfigFile, broken);

        var ex = Assert.Throws<BrowserConfigReadException>(
            () => BrowserConfigStore.Update(ConfigFile, c => c.ViewportWidth = 1701));

        Assert.Contains("browser.json", ex.Message);
        Assert.Equal(broken, File.ReadAllText(ConfigFile));
    }

    [Fact]
    public void Update_RepairedFile_PartialPatchKeepsNeighbours()
    {
        // #147: после исправления MaxPages частичный патч применяется и
        // сохраняет соседние поля (Headless/Locale не слетают в дефолты).
        Directory.CreateDirectory(_root);
        File.WriteAllText(ConfigFile, """{"Headless":true,"ViewportWidth":900,"Locale":"de-DE","MaxPages":8}""");

        BrowserConfigStore.Update(ConfigFile, c => c.ViewportWidth = 1701);

        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.Equal(1701, config.ViewportWidth);
        Assert.True(config.Headless);
        Assert.Equal("de-DE", config.Locale);
        Assert.Equal(8, config.MaxPages);
    }

    [Fact]
    public async Task Update_ConcurrentPatches_BothSurvive()
    {
        // #146: два параллельных Update с разными полями — чтение, мутация и
        // запись под одним гейтом, обе правки выживают (раньше Load→mutate→Save
        // терял правку того, кто завершался вторым).
        BrowserConfigStore.Save(ConfigFile, new BrowserConfig { ViewportWidth = 900, Locale = "de-DE" });

        var start = new Barrier(2);
        var tasks = new[]
        {
            Task.Run(() =>
            {
                start.SignalAndWait();
                BrowserConfigStore.Update(ConfigFile, c => c.ViewportWidth = 1701);
            }),
            Task.Run(() =>
            {
                start.SignalAndWait();
                BrowserConfigStore.Update(ConfigFile, c => c.Locale = "fr-FR");
            }),
        };
        await Task.WhenAll(tasks);

        var config = BrowserConfigStore.Load(ConfigFile);

        Assert.Equal(1701, config.ViewportWidth);
        Assert.Equal("fr-FR", config.Locale);
    }
}