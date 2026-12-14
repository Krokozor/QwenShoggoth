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
        // Idle-таймаут LLM-стрима: 120с дефолт (OpenAiLlmClient.DefaultIdleTimeout).
        Assert.Equal(120, options.LlmStreamIdleTimeoutSeconds);
    }

    [Fact]
    public void Load_MinusOneIdleTimeout_KeptAsNoTimeout()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "llmStreamIdleTimeoutSeconds": -1 }""");

        var options = HostSettingsStore.Load(path);

        // -1 = «без таймаута» — легальное значение (паттерн shell-таймаутов).
        Assert.Equal(-1, options.LlmStreamIdleTimeoutSeconds);
    }

    [Fact]
    public void Load_InvalidIdleTimeout_SanitizedToDefault()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");

        // 0 и значения глубже -1 — мусор ручной правки → дефолт (Sanitize).
        File.WriteAllText(path, """{ "llmStreamIdleTimeoutSeconds": 0 }""");
        Assert.Equal(120, HostSettingsStore.Load(path).LlmStreamIdleTimeoutSeconds);

        File.WriteAllText(path, """{ "llmStreamIdleTimeoutSeconds": -7 }""");
        Assert.Equal(120, HostSettingsStore.Load(path).LlmStreamIdleTimeoutSeconds);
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
