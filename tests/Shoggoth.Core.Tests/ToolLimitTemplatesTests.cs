using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Browser;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Core.Tools.Web;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Внутренняя конвенция описаний настраиваемых тулз (ToolLimitTemplates):
/// плейсхолдеры {{tool_смысл}} рендерятся в текущие значения настроек при
/// каждом доступе к Definition; -1 («без лимита») — смысловой фразой;
/// неизвестный плейсхолдер остаётся как есть; рендер не ломает JSON-схему.
/// </summary>
public class ToolLimitTemplatesTests
{
    private static ToolDefinition Sample(ToolLimitsOptions? limits) => new()
    {
        Name = "sample",
        Description =
            "ctx: {{browser_extract_pagination}}; {{shell_timeout_policy}} {{unknown_thing}}",
        ParametersJsonSchema =
            """{"type":"object","properties":{"limit":{"type":"integer","description":"{{browser_extract_pagination}}"}},"required":[]}""",
    };

    [Fact]
    public void Render_Defaults_ConcreteNumbers()
    {
        var rendered = ToolLimitTemplates.Render(Sample(null), null);

        Assert.Contains("100 lines by default, max 500", rendered.Description);
        Assert.Contains("default 60 s; timeout_seconds is clamped to 600 s.", rendered.Description);
    }

    [Fact]
    public void Render_MinusOne_SemanticPhrases()
    {
        // -1 («без лимита») модель не поймёт — рендерим фразой.
        var limits = new ToolLimitsOptions
        {
            Browser = { ExtractDefaultLines = -1, ExtractMaxLines = -1 },
            Shell = { DefaultTimeoutSeconds = -1, MaxTimeoutSeconds = -1 },
        };

        var rendered = ToolLimitTemplates.Render(Sample(limits), limits);

        Assert.Contains("all lines by default, no max", rendered.Description);
        Assert.Contains("no timeout by default; no ceiling on timeout_seconds.", rendered.Description);
        Assert.DoesNotContain("-1", rendered.Description);
    }

    [Fact]
    public void Render_CustomValues()
    {
        var limits = new ToolLimitsOptions
        {
            Browser = { WaitDefaultTimeoutMs = 5000, WaitMaxTimeoutMs = -1 },
            Pty = { ReadDefaultMaxBytes = -1 },
            LoadImage = { MaxImagesPerCall = 3 },
            WebFetch = { DefaultMaxBytes = -1 },
        };
        var raw = new ToolDefinition
        {
            Name = "t",
            Description =
                "{{browser_wait_timeout}}|{{pty_read_default_bytes}}|" +
                "{{load_image_cap}}|{{webfetch_budget}}",
            ParametersJsonSchema = "{}",
        };

        var rendered = ToolLimitTemplates.Render(raw, limits);

        Assert.Contains("Default 5000 ms, no max.", rendered.Description);
        Assert.Contains("no limit (all new output)", rendered.Description);
        Assert.Contains("Up to 3 images per call.", rendered.Description);
        Assert.Contains("|none", rendered.Description); // webfetch: бюджета нет по умолчанию
    }

    [Fact]
    public void Render_WebFetchBudget_MiBFormatting()
    {
        var limits = new ToolLimitsOptions();
        var raw = new ToolDefinition
        {
            Name = "t",
            Description = "{{webfetch_budget}}",
            ParametersJsonSchema = "{}",
        };

        // Дефолт 5 МиБ — ровное число, рендерим «5 MiB».
        Assert.Equal("5 MiB", ToolLimitTemplates.Render(raw, limits).Description);

        // Некратно-Мибовское значение — байты.
        limits.WebFetch.DefaultMaxBytes = 1500 * 1024;
        Assert.Equal("1536000 bytes", ToolLimitTemplates.Render(raw, limits).Description);
    }

    [Fact]
    public void Render_UnknownPlaceholder_LeftAsIs()
    {
        var rendered = ToolLimitTemplates.Render(Sample(null), null);

        // Опечатка в шаблоне видна, а не глотается молча.
        Assert.Contains("{{unknown_thing}}", rendered.Description);
    }

    [Fact]
    public void Render_KeepsSchemaValidJson()
    {
        var limits = new ToolLimitsOptions { Browser = { ExtractMaxLines = -1 } };

        var rendered = ToolLimitTemplates.Render(Sample(limits), limits);

        // BuildPayload парсит схему через JsonNode.Parse — рендер обязан
        // оставлять JSON валидным (значения плейсхолдеров без кавычек/скобок).
        using var document = System.Text.Json.JsonDocument.Parse(rendered.ParametersJsonSchema);
        Assert.Equal("object", document.RootElement.GetProperty("type").GetString());
        var description = document.RootElement
            .GetProperty("properties").GetProperty("limit")
            .GetProperty("description").GetString();
        Assert.Contains("100 lines by default, no max", description);
    }

    [Fact]
    public void Render_NoPlaceholders_SameInstance()
    {
        var raw = new ToolDefinition
        {
            Name = "t",
            Description = "no placeholders",
            ParametersJsonSchema = "{}",
        };

        // Быстрый путь: без плейсхолдеров — тот же инстанс, без аллокаций.
        Assert.Same(raw, ToolLimitTemplates.Render(raw, new ToolLimitsOptions()));
    }

    [Fact]
    public void Render_ScannerEdgeCases()
    {
        var options = new ToolLimitsOptions();

        // Соседние плейсхолдеры — оба отрендерились (одиночный проход сканера).
        var adjacent = new ToolDefinition
        {
            Name = "t",
            Description = "{{load_image_cap}}{{browser_wait_timeout}}",
            ParametersJsonSchema = "{}",
        };
        Assert.Equal(
            "Up to 8 images per call.Default 10000 ms, max 120000 ms.",
            ToolLimitTemplates.Render(adjacent, options).Description);

        // Незакрытый плейсхолдер — хвост остаётся как есть (видимый битый шаблон).
        var unterminated = new ToolDefinition
        {
            Name = "t",
            Description = "x {{broken",
            ParametersJsonSchema = "{}",
        };
        Assert.Equal("x {{broken", ToolLimitTemplates.Render(unterminated, options).Description);

        // Пустое имя — вне каталога, остаётся как есть.
        var empty = new ToolDefinition
        {
            Name = "t",
            Description = "{{}}",
            ParametersJsonSchema = "{}",
        };
        Assert.Equal("{{}}", ToolLimitTemplates.Render(empty, options).Description);
    }

    [Fact]
    public void Render_ReadFileGrepPolicies()
    {
        var raw = new ToolDefinition
        {
            Name = "t",
            Description =
                "{{read_file_whole_policy}}|{{read_file_line_policy}}|{{grep_preview_policy}}",
            ParametersJsonSchema = "{}",
        };

        // Дефолты: конкретные числа.
        var defaults = ToolLimitTemplates.Render(raw, null);
        Assert.Contains("only files up to 8 KB are read whole", defaults.Description);
        Assert.Contains("Long lines are capped at 400 characters", defaults.Description);
        Assert.Contains("up to 100 matches, 8000 characters", defaults.Description);

        // -1 («без лимита»): смысловые фразы, сырых -1 нет.
        var unlimited = new ToolLimitsOptions
        {
            ReadFile = { MaxWholeFileBytes = -1, MaxLineChars = -1 },
            Grep = { MaxMatches = -1, MaxOutputChars = -1 },
        };
        var rendered = ToolLimitTemplates.Render(raw, unlimited);
        Assert.Contains("files of any size are read whole (no threshold)", rendered.Description);
        Assert.Contains("Long lines are not capped", rendered.Description);
        Assert.Contains("The preview is not capped", rendered.Description);

        // Частичный кап grep: только активная граница.
        var partial = new ToolLimitsOptions { Grep = { MaxMatches = -1 } };
        var partialRendered = ToolLimitTemplates.Render(raw, partial);
        Assert.Contains("The preview is capped: 8000 characters", partialRendered.Description);
    }

    [Fact]
    public void KnownPlaceholders_CatalogComplete()
    {
        // Каталог конвенции: имя → источник. Guard-тест сверяет описания тулз
        // с этим списком (опечатка в {{...}} роняет сборку).
        Assert.Equal(
            new[]
            {
                "browser_extract_pagination",
                "browser_wait_timeout",
                "grep_preview_policy",
                "load_image_cap",
                "pty_read_default_bytes",
                "read_file_line_policy",
                "read_file_whole_policy",
                "shell_timeout_policy",
                "webfetch_budget",
            },
            ToolLimitTemplates.KnownPlaceholders.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void RealTool_DefinitionRendersLiveSettings()
    {
        // Мутабельный синглтон: правка настроек отражается в описании при
        // следующем доступе — без перерегистрации тулзы.
        var limits = new ToolLimitsOptions { Browser = { ExtractDefaultLines = 25 } };
        var tool = new BrowserExtractTool(new FakeBrowserHub(), limits);

        Assert.Contains("25 lines by default, max 500", tool.Definition.Description);

        limits.Browser.ExtractDefaultLines = 42;
        Assert.Contains("42 lines by default, max 500", tool.Definition.Description);
    }

    [Fact]
    public void HandwrittenSchemas_AfterRender_ValidJson()
    {
        // pty_read и shell — рукописные JSON-схемы с плейсхолдерами: рендер
        // не должен ломать валидность.
        var limits = new ToolLimitsOptions { Pty = { ReadDefaultMaxBytes = -1 } };
        var pty = new PtyReadTool(null!, limits);
        var shell = new ShellTool(limits, null!, null!);

        using var ptyDoc = System.Text.Json.JsonDocument.Parse(pty.Definition.ParametersJsonSchema);
        Assert.Equal("object", ptyDoc.RootElement.GetProperty("type").GetString());
        Assert.Contains(
            "no limit (all new output)",
            ptyDoc.RootElement.GetProperty("properties").GetProperty("max_bytes")
                .GetProperty("description").GetString());

        using var shellDoc = System.Text.Json.JsonDocument.Parse(shell.Definition.ParametersJsonSchema);
        Assert.Equal("object", shellDoc.RootElement.GetProperty("type").GetString());
        Assert.Contains(
            "default 60 s; timeout_seconds is clamped to 600 s.",
            shellDoc.RootElement.GetProperty("properties").GetProperty("timeout_seconds")
                .GetProperty("description").GetString());
    }

    [Fact]
    public void ReflectionTools_Schemas_AfterRender_ValidJson()
    {
        // load_image и webfetch — схемы из атрибутов ([Tool]+Args): то же правило.
        var limits = new ToolLimitsOptions();
        var loadImage = new LoadImageTool(new MultimodalOptions(), limits);
        var webFetch = new WebFetchTool(limits);

        using var loadImageDoc = System.Text.Json.JsonDocument.Parse(loadImage.Definition.ParametersJsonSchema);
        Assert.Contains(
            "Up to 8 images per call.",
            loadImage.Definition.Description);
        Assert.Equal("object", loadImageDoc.RootElement.GetProperty("type").GetString());

        using var webFetchDoc = System.Text.Json.JsonDocument.Parse(webFetch.Definition.ParametersJsonSchema);
        Assert.Contains("Default response budget: 5 MiB.", webFetch.Definition.Description);
        Assert.Equal("object", webFetchDoc.RootElement.GetProperty("type").GetString());
    }
}
