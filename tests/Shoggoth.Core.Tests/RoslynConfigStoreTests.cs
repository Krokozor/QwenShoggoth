using Shoggoth.Core.Roslyn;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// config/roslyn.json (ROSLYN.md): политика BrowserConfigStore — отсутствующий или
/// битый файл не роняет хост, дефолты + предупреждение; round-trip Save/Load;
/// Sanitize клампит мусор из конфига.
/// </summary>
public class RoslynConfigStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_roslyncfg_" + Guid.NewGuid().ToString("N")[..8]);

    private string ConfigFile => Path.Combine(_root, "roslyn.json");

    public RoslynConfigStoreTests() => Directory.CreateDirectory(_root);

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
        var options = RoslynConfigStore.Load(ConfigFile);

        Assert.True(options.Enabled);          // мастер-тумблер вкл
        Assert.Equal(60, options.TimeoutSeconds);
        Assert.Equal(0, options.IdleUnloadMinutes); // выгрузка по простою выкл (дефолт волны 1)
        Assert.False(options.PreCheck);       // волна 2 не реализована
    }

    [Fact]
    public void Load_BrokenJson_DefaultsWithWarning()
    {
        File.WriteAllText(ConfigFile, "{ это не json");
        var warnings = new List<string>();

        var options = RoslynConfigStore.Load(ConfigFile, warnings.Add);

        Assert.True(options.Enabled);
        var warning = Assert.Single(warnings);
        Assert.Contains("roslyn.json", warning);
        Assert.Contains("битый JSON", warning);
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        var options = new RoslynOptions
        {
            Enabled = false,
            TimeoutSeconds = 120,
            IdleUnloadMinutes = 30,
            PreCheck = true,
        };
        RoslynConfigStore.Save(ConfigFile, options);

        var loaded = RoslynConfigStore.Load(ConfigFile);

        Assert.False(loaded.Enabled);
        Assert.Equal(120, loaded.TimeoutSeconds);
        Assert.Equal(30, loaded.IdleUnloadMinutes);
        Assert.True(loaded.PreCheck);
    }

    [Fact]
    public void Load_SanitizesJunk()
    {
        // Отрицательные/нулевые значения — правка руками; UI их не пропускает, файл — да.
        File.WriteAllText(ConfigFile, """
        {
          "timeoutSeconds": -5,
          "idleUnloadMinutes": -3
        }
        """);

        var options = RoslynConfigStore.Load(ConfigFile);

        Assert.Equal(5, options.TimeoutSeconds);    // кламп к мин
        Assert.Equal(0, options.IdleUnloadMinutes); // отрицательное → 0
    }
}
