using Shoggoth.Core.Runtime;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Настройки рантайма хоста (config/settings.json, волна 3). Политика как у
/// остальных конфиг-сторов: отсутствующий/битый файл → дефолты с предупреждением.
/// </summary>
public class HostSettingsStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_hostset_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void Load_MissingFile_Defaults()
    {
        var options = HostSettingsStore.Load(Path.Combine(_root, "settings.json"));

        // QP-урок: промпт жжёт память — сохранение промптов по умолчанию ВЫКЛ.
        Assert.False(options.SavePrompts);
        Assert.Equal(3, options.RepeatWarningThreshold);
    }

    [Fact]
    public void Load_ValidFile_ReadsValues()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "savePrompts": true }""");

        var options = HostSettingsStore.Load(path);

        Assert.True(options.SavePrompts);
    }

    [Fact]
    public void Load_CorruptFile_DefaultsWithWarning()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "{broken json");

        var warnings = new List<string>();
        var options = HostSettingsStore.Load(path, warnings.Add);

        Assert.False(options.SavePrompts);
        Assert.Single(warnings);
        Assert.Contains("settings.json", warnings[0]);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(50, 50)]
    [InlineData(-1, 3)]
    [InlineData(1, 3)]
    [InlineData(51, 3)]
    public void Load_RepeatThreshold_PreservesExistingSettings(int threshold, int expected)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        var json = System.Text.Json.JsonSerializer.Serialize(new { savePrompts = true, repeatWarningThreshold = threshold });
        File.WriteAllText(path, json);
        var loaded = HostSettingsStore.Load(path);
        Assert.Equal(expected, loaded.RepeatWarningThreshold);
        Assert.True(loaded.SavePrompts);
        HostSettingsStore.Save(path, loaded);
        Assert.Equal(expected, HostSettingsStore.Load(path).RepeatWarningThreshold);
    }

    [Fact]
    public void Save_ThenLoad_RoundTrip()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        HostSettingsStore.Save(path, new HostRuntimeOptions { SavePrompts = true });

        var options = HostSettingsStore.Load(path);

        Assert.True(options.SavePrompts);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
