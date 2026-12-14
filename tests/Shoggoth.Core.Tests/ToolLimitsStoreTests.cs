using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Хранилище лимитов тулз (config/tools.json): дефолты, round-trip,
/// битый файл → дефолты с предупреждением (политика «битый конфиг не роняет хост»).
/// </summary>
public class ToolLimitsStoreTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "shoggoth_toollimits_" + Guid.NewGuid().ToString("N")[..8]);

    public ToolLimitsStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    private string FilePath => Path.Combine(_dir, "tools.json");

    [Fact]
    public void Load_MissingFile_Defaults()
    {
        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(400, options.ReadFile.MaxLineChars);
        Assert.Equal(8 * 1024, options.ReadFile.MaxWholeFileBytes);
        Assert.Equal(100, options.Grep.MaxMatches);
        Assert.Equal(60, options.Shell.DefaultTimeoutSeconds);
        Assert.Equal(50, options.MaxToolCallsPerTurn);
        Assert.True(options.AutoCap.Enabled);
        Assert.Equal(8 * 1024, options.AutoCap.ThresholdChars);
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        var options = new ToolLimitsOptions
        {
            ReadFile = { MaxLineChars = 800, MaxFileBytes = 64 * 1024 * 1024 },
            Grep = { MaxMatches = 500 },
            Shell = { DefaultTimeoutSeconds = 120 },
            AutoCap = { Enabled = false, ThresholdChars = 16 * 1024 },
        };
        ToolLimitsStore.Save(FilePath, options);

        var loaded = ToolLimitsStore.Load(FilePath);

        Assert.Equal(800, loaded.ReadFile.MaxLineChars);
        Assert.Equal(64 * 1024 * 1024, loaded.ReadFile.MaxFileBytes);
        Assert.Equal(500, loaded.Grep.MaxMatches);
        Assert.Equal(120, loaded.Shell.DefaultTimeoutSeconds);
        Assert.False(loaded.AutoCap.Enabled);
        Assert.Equal(16 * 1024, loaded.AutoCap.ThresholdChars);
        // Неперечисленные поля — дефолты (десериализация не затирает их нулями).
        Assert.Equal(32_000, loaded.ReadFile.MaxOutputChars);
    }

    [Fact]
    public void Load_CorruptFile_DefaultsWithWarning()
    {
        File.WriteAllText(FilePath, "{ это не json");
        string? warning = null;

        var options = ToolLimitsStore.Load(FilePath, message => warning = message);

        Assert.NotNull(warning);
        Assert.Contains("битый JSON", warning);
        Assert.Equal(400, options.ReadFile.MaxLineChars); // дефолты живы
    }

    [Fact]
    public void Load_PartialJson_MissingSectionsAreDefaults()
    {
        File.WriteAllText(FilePath, """{"grep":{"maxMatches":42}}""");

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(42, options.Grep.MaxMatches);
        Assert.Equal(400, options.ReadFile.MaxLineChars);
        Assert.True(options.AutoCap.Enabled);
    }

    [Fact]
    public void SaveLoad_MaxToolCallsPerTurn_RoundTrip()
    {
        // -1 (лимит выключен) переживает round-trip через tools.json.
        var options = new ToolLimitsOptions { MaxToolCallsPerTurn = -1 };
        ToolLimitsStore.Save(FilePath, options);

        var loaded = ToolLimitsStore.Load(FilePath);

        Assert.Equal(-1, loaded.MaxToolCallsPerTurn);
    }

    [Fact]
    public void Load_MaxToolCallsPerTurn_InvalidValues_SanitizedToDefaults()
    {
        // 0 и значения глубже -1 — мусорная правка руками → дефолт 50.
        File.WriteAllText(FilePath, """{"maxToolCallsPerTurn": 0}""");
        Assert.Equal(50, ToolLimitsStore.Load(FilePath).MaxToolCallsPerTurn);

        File.WriteAllText(FilePath, """{"maxToolCallsPerTurn": -2}""");
        Assert.Equal(50, ToolLimitsStore.Load(FilePath).MaxToolCallsPerTurn);
    }

    [Fact]
    public void Load_ShellTimeoutMinusOne_KeptAsInfinite()
    {
        // Таймауты shell — единственное исключение из правила W5-10:
        // -1 = «без таймаута» легитимен и переживает round-trip.
        File.WriteAllText(FilePath, """
        {"shell":{"defaultTimeoutSeconds":-1,"maxTimeoutSeconds":-1}}
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(-1, options.Shell.DefaultTimeoutSeconds);
        Assert.Equal(-1, options.Shell.MaxTimeoutSeconds);
    }

    [Fact]
    public void Load_ShellTimeoutBelowMinusOne_SanitizedToDefaults()
    {
        // -2 и глубже — уже не «бесконечность», а мусорная правка руками.
        File.WriteAllText(FilePath, """
        {"shell":{"defaultTimeoutSeconds":-2,"maxTimeoutSeconds":-100}}
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(60, options.Shell.DefaultTimeoutSeconds);
        Assert.Equal(600, options.Shell.MaxTimeoutSeconds);
    }

    [Fact]
    public void Load_NegativeValues_SanitizedToDefaults()
    {
        // W5-10 (волна 5): ручная правка tools.json мусорными значениями —
        // тулзы не должны падать на line[..-5] и пустых превью. Значения глубже
        // -1 — мусор для любого поля; легальный -1 капов контекста проверяется
        // в Load_UnlimitedMinusOne_KeptForContextCaps (у autoCap -1 тоже мусор —
        // там выключатель Enabled).
        File.WriteAllText(FilePath, """
        {
          "readFile": { "maxLineChars": -5, "maxOutputChars": 0, "defaultLimit": -5 },
          "grep": { "maxMatches": -100, "matchTimeoutSeconds": 0 },
          "shell": { "defaultTimeoutSeconds": -60, "maxTimeoutSeconds": 0 },
          "autoCap": { "thresholdChars": -1, "previewChars": 0 }
        }
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(400, options.ReadFile.MaxLineChars);
        Assert.Equal(32_000, options.ReadFile.MaxOutputChars);
        Assert.Equal(400, options.ReadFile.DefaultLimit);
        Assert.Equal(100, options.Grep.MaxMatches);
        Assert.Equal(2, options.Grep.MatchTimeoutSeconds);
        Assert.Equal(60, options.Shell.DefaultTimeoutSeconds);
        Assert.Equal(600, options.Shell.MaxTimeoutSeconds);
        Assert.Equal(8 * 1024, options.AutoCap.ThresholdChars);
        Assert.Equal(2 * 1024, options.AutoCap.PreviewChars);
    }

    [Fact]
    public void Load_UnlimitedMinusOne_KeptForContextCaps()
    {
        // -1 = «без лимита» легален для капов контекста (read_file/grep/webfetch)
        // и переживает round-trip через tools.json.
        File.WriteAllText(FilePath, """
        {
          "readFile": { "maxLineChars": -1, "maxOutputChars": -1, "defaultLimit": -1, "maxWholeFileBytes": -1 },
          "grep": { "maxMatches": -1, "maxOutputChars": -1, "maxLineChars": -1 },
          "webFetch": { "defaultMaxBytes": -1, "timeoutSeconds": -1 }
        }
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(-1, options.ReadFile.MaxLineChars);
        Assert.Equal(-1, options.ReadFile.MaxOutputChars);
        Assert.Equal(-1, options.ReadFile.DefaultLimit);
        Assert.Equal(-1, options.ReadFile.MaxWholeFileBytes);
        Assert.Equal(-1, options.Grep.MaxMatches);
        Assert.Equal(-1, options.Grep.MaxOutputChars);
        Assert.Equal(-1, options.Grep.MaxLineChars);
        Assert.Equal(-1, options.WebFetch.DefaultMaxBytes);
        Assert.Equal(-1, options.WebFetch.TimeoutSeconds);
    }

    [Fact]
    public void Load_MemoryGuardsMinusOne_SanitizedToDefaults()
    {
        // Memory-страховки (ReadAllLines держит файл в памяти), ReDoS-таймаут,
        // потолок редиректов и длина URL: -1 — мусор → дефолты.
        File.WriteAllText(FilePath, """
        {
          "readFile": { "maxFileBytes": -1 },
          "grep": { "maxFileBytes": -1, "matchTimeoutSeconds": -1 },
          "webFetch": { "maxRedirects": -1, "maxUrlLength": -1 }
        }
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(16 * 1024 * 1024, options.ReadFile.MaxFileBytes);
        Assert.Equal(2 * 1024 * 1024, options.Grep.MaxFileBytes);
        Assert.Equal(2, options.Grep.MatchTimeoutSeconds);
        Assert.Equal(5, options.WebFetch.MaxRedirects);
        Assert.Equal(2048, options.WebFetch.MaxUrlLength);
    }

    // ── Новые секции (load_image, pty, browser, detach-записи, multimodal) ──

    [Fact]
    public void Load_MissingFile_NewSectionsDefaults()
    {
        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(50, options.Shell.MaxDetachedRecords);
        Assert.Equal(8, options.LoadImage.MaxImagesPerCall);
        Assert.Equal(64 * 1024, options.Pty.ReadDefaultMaxBytes);
        Assert.Equal(100, options.Browser.ExtractDefaultLines);
        Assert.Equal(500, options.Browser.ExtractMaxLines);
        Assert.Equal(10_000, options.Browser.WaitDefaultTimeoutMs);
        Assert.Equal(100, options.Browser.WaitMinTimeoutMs);
        Assert.Equal(120_000, options.Browser.WaitMaxTimeoutMs);
        Assert.Equal(10 * 1024 * 1024, options.Multimodal.MaxUploadBytes);
        Assert.Equal(new[] { "image/png", "image/jpeg", "image/gif", "image/webp" },
            options.Multimodal.AllowedMimeTypes);
        Assert.Equal(1024, options.Multimodal.ImageTokenEstimate);
    }

    [Fact]
    public void SaveLoad_NewSections_RoundTrip()
    {
        // -1 («без лимита») для капов контекста переживает round-trip.
        var options = new ToolLimitsOptions
        {
            Shell = { MaxDetachedRecords = 10 },
            LoadImage = { MaxImagesPerCall = -1 },
            Pty = { ReadDefaultMaxBytes = -1 },
            Browser =
            {
                ExtractDefaultLines = 50,
                ExtractMaxLines = -1,
                WaitDefaultTimeoutMs = 5000,
                WaitMinTimeoutMs = 50,
                WaitMaxTimeoutMs = -1,
            },
            Multimodal =
            {
                MaxUploadBytes = 20 * 1024 * 1024,
                AllowedMimeTypes = ["image/png"],
                ImageTokenEstimate = 2048,
            },
        };
        ToolLimitsStore.Save(FilePath, options);

        var loaded = ToolLimitsStore.Load(FilePath);

        Assert.Equal(10, loaded.Shell.MaxDetachedRecords);
        Assert.Equal(-1, loaded.LoadImage.MaxImagesPerCall);
        Assert.Equal(-1, loaded.Pty.ReadDefaultMaxBytes);
        Assert.Equal(50, loaded.Browser.ExtractDefaultLines);
        Assert.Equal(-1, loaded.Browser.ExtractMaxLines);
        Assert.Equal(5000, loaded.Browser.WaitDefaultTimeoutMs);
        Assert.Equal(50, loaded.Browser.WaitMinTimeoutMs);
        Assert.Equal(-1, loaded.Browser.WaitMaxTimeoutMs);
        Assert.Equal(20 * 1024 * 1024, loaded.Multimodal.MaxUploadBytes);
        Assert.Equal(new[] { "image/png" }, loaded.Multimodal.AllowedMimeTypes);
        Assert.Equal(2048, loaded.Multimodal.ImageTokenEstimate);
    }

    [Fact]
    public void Load_NewSectionsMinusOne_KeptForContextCaps()
    {
        // Капы контекста новых секций: -1 = «без лимита» легален.
        File.WriteAllText(FilePath, """
        {
          "loadImage": { "maxImagesPerCall": -1 },
          "pty": { "readDefaultMaxBytes": -1 },
          "browser":
            { "extractDefaultLines": -1, "extractMaxLines": -1, "waitMaxTimeoutMs": -1 }
        }
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(-1, options.LoadImage.MaxImagesPerCall);
        Assert.Equal(-1, options.Pty.ReadDefaultMaxBytes);
        Assert.Equal(-1, options.Browser.ExtractDefaultLines);
        Assert.Equal(-1, options.Browser.ExtractMaxLines);
        Assert.Equal(-1, options.Browser.WaitMaxTimeoutMs);
    }

    [Fact]
    public void Load_NewSectionsGuards_SanitizedToDefaults()
    {
        // Страховки новых секций (потолок detach-записей, дефолт/нижняя
        // граница wait, мультимодальные лимиты): -1/0 — мусор → дефолты.
        File.WriteAllText(FilePath, """
        {
          "shell": { "maxDetachedRecords": -1 },
          "browser": { "waitDefaultTimeoutMs": 0, "waitMinTimeoutMs": -5 },
          "multimodal": { "maxUploadBytes": -1, "imageTokenEstimate": 0, "allowedMimeTypes": [] },
          "loadImage": { "maxImagesPerCall": -2 },
          "pty": { "readDefaultMaxBytes": 0 }
        }
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(50, options.Shell.MaxDetachedRecords);
        Assert.Equal(10_000, options.Browser.WaitDefaultTimeoutMs);
        Assert.Equal(100, options.Browser.WaitMinTimeoutMs);
        Assert.Equal(10 * 1024 * 1024, options.Multimodal.MaxUploadBytes);
        Assert.Equal(1024, options.Multimodal.ImageTokenEstimate);
        Assert.Equal(new[] { "image/png", "image/jpeg", "image/gif", "image/webp" },
            options.Multimodal.AllowedMimeTypes);
        Assert.Equal(8, options.LoadImage.MaxImagesPerCall);
        Assert.Equal(64 * 1024, options.Pty.ReadDefaultMaxBytes);
    }

    [Fact]
    public void Load_WaitMinAboveMax_MinLoweredToMax()
    {
        // min выше max (обе положительные — ручная правка): потолок —
        // страховка, нижняя граница подстраивается под него (Math.Clamp в
        // browser_wait при min > max кинул бы исключение).
        File.WriteAllText(FilePath, """
        {
          "browser": { "waitMinTimeoutMs": 5000, "waitMaxTimeoutMs": 1000 }
        }
        """);

        var options = ToolLimitsStore.Load(FilePath);

        Assert.Equal(1000, options.Browser.WaitMinTimeoutMs);
        Assert.Equal(1000, options.Browser.WaitMaxTimeoutMs);
    }
}
