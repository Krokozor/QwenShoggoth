using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Core.Tools.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Guard-тесты конвенции описаний тулз (DESIGN.md §22.5, ToolLimitTemplates):
/// 1. каждый плейсхолдер {{...}} в описаниях [Tool]/[ToolParameter] есть в
///    каталоге рендерера (опечатка роняет сборку, а не молча уходит модели);
/// 2. в описаниях нет битых {{-фрагментов (незакрытых/пустых);
/// 3. рендер всех [Tool]-тулз не оставляет плейсхолдеров и сохраняет валидный
///    JSON-схему;
/// 4. схемы с плейсхолдерами (shell, pty_read, read_file, grep) рендерятся в
///    валидный JSON и при дефолтах, и при -1 («без лимита»).
/// </summary>
public class ToolDescriptionConventionTests
{
    /// <summary>{{имя}} — имя без фигурных скобок (ловит и мусор с пробелами).</summary>
    private static readonly Regex Placeholder = new(@"\{\{([^{}]*)\}\}", RegexOptions.Compiled);

    /// <summary>Все [Tool]-классы сборки Shoggoth.Core.</summary>
    private static IEnumerable<Type> ToolTypes() =>
        typeof(ITool).Assembly
            .GetTypes()
            .Where(t => t.GetCustomAttribute<ToolAttribute>() is not null);

    /// <summary>Сырые описания тулзы: [Tool].Description + [ToolParameter] Args.</summary>
    private static IEnumerable<string> RawDescriptions(Type toolType)
    {
        yield return toolType.GetCustomAttribute<ToolAttribute>()!.Description;

        var args = toolType.GetNestedType("Args");
        if (args is not null)
        {
            foreach (var property in args.GetProperties())
            {
                var description = property.GetCustomAttribute<ToolParameterAttribute>()?.Description;
                if (description is not null)
                {
                    yield return description;
                }
            }
        }
    }

    [Fact]
    public void Placeholders_AllInCatalog()
    {
        var known = ToolLimitTemplates.KnownPlaceholders.ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(known);

        foreach (var toolType in ToolTypes())
        {
            foreach (var text in RawDescriptions(toolType))
            {
                foreach (Match match in Placeholder.Matches(text))
                {
                    var name = match.Groups[1].Value;
                    Assert.True(known.Contains(name),
                        $"Плейсхолдер {{{{{name}}}}} в описании тулзы {toolType.Name} " +
                        "отсутствует в каталоге ToolLimitTemplates.Fragments.");
                }
            }
        }
    }

    [Fact]
    public void Descriptions_NoBrokenPlaceholders()
    {
        // Каждый "{{" обязан быть частью целого {{имя}}: незакрытый/пустой
        // плейсхолдер — битый шаблон (сканер оставил бы его как есть).
        foreach (var toolType in ToolTypes())
        {
            foreach (var text in RawDescriptions(toolType))
            {
                var stripped = Placeholder.Replace(text, string.Empty);
                Assert.DoesNotContain("{{", stripped);
            }
        }
    }

    [Fact]
    public void NoHandwrittenJsonSchemas_InToolSources()
    {
        // Единый стиль описаний (QP): схема тулзы строится из [Tool]/[ToolParameter]
        // через ToolSchema.From. Рукописные JSON-схемы (ParametersJsonSchema = """{...}""")
        // запрещены — иначе стиль «ручного JSON» размножается снова (инцидент: агенты
        // брали некорректный пример и плодили manual-схемы). Динамические тулзы
        // (MCP/Bundle/Script) схему не пишут руками и под правило не попадают.
        var toolsDir = FindToolsDir();
        Assert.NotNull(toolsDir);

        foreach (var file in Directory.EnumerateFiles(toolsDir!, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("ParametersJsonSchema = \"\"\"", text);
        }
    }

    /// <summary>Каталог src/Shoggoth.Core/Tools от корня репозитория (из bin-каталога).</summary>
    private static string? FindToolsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Shoggoth.slnx")))
        {
            dir = dir.Parent;
        }

        return dir is null ? null : Path.Combine(dir.FullName, "src", "Shoggoth.Core", "Tools");
    }

    [Fact]
    public void AllToolClasses_HaveNestedArgs()
    {
        // [Tool] регистрируется через ToolSchema.From, который ТРЕБУЕТ вложенный
        // Args (иначе InvalidOperationException на регистрации — BundleStatusTool
        // однажды уронил старт хоста на этом).
        foreach (var toolType in ToolTypes())
        {
            Assert.True(toolType.GetNestedType("Args") is not null,
                $"тулза {toolType.Name} имеет [Tool], но без вложенного класса Args — " +
                "ToolSchema.From бросит на регистрации (краш старта хоста)");
        }
    }

    [Fact]
    public void RenderedTools_NoPlaceholdersLeft_ValidSchema()
    {
        foreach (var toolType in ToolTypes())
        {
            // [Tool] без вложенного Args не регистрируется через ToolSchema —
            // такие классы (если появятся) пропускаем: рендерить нечего.
            if (toolType.GetNestedType("Args") is null)
            {
                continue;
            }

            var rendered = ToolLimitTemplates.Render(ToolSchema.From(toolType), null);

            Assert.DoesNotContain("{{", rendered.Description);
            Assert.DoesNotContain("{{", rendered.ParametersJsonSchema);

            using var document = JsonDocument.Parse(rendered.ParametersJsonSchema);
            Assert.Equal("object", document.RootElement.GetProperty("type").GetString());
        }
    }

    [Fact]
    public void HandwrittenSchemas_Rendered_ValidJson()
    {
        // shell и pty_read — описания с плейсхолдерами ([ToolParameter]);
        // рендер при дефолтах и при -1 («без лимита») остаётся валидным JSON.
        var defaults = new ToolLimitsOptions();
        var shell = new ShellTool(defaults, null!, null!).Definition;
        var pty = new PtyReadTool(null!, defaults).Definition;

        Assert.Contains("default 60 s; timeout_seconds is clamped to 600 s.", shell.ParametersJsonSchema);
        Assert.Contains("(default: 65536 bytes)", pty.ParametersJsonSchema);

        foreach (var definition in new[] { shell, pty })
        {
            Assert.DoesNotContain("{{", definition.Description);
            Assert.DoesNotContain("{{", definition.ParametersJsonSchema);
            using var document = JsonDocument.Parse(definition.ParametersJsonSchema);
            Assert.Equal("object", document.RootElement.GetProperty("type").GetString());
        }
    }

    [Fact]
    public void HandwrittenSchemas_UnlimitedSettings_RenderedAsPhrases()
    {
        // -1 («без лимита») — смысловой фразой, JSON остаётся валидным.
        var unlimited = new ToolLimitsOptions
        {
            Shell = { DefaultTimeoutSeconds = -1, MaxTimeoutSeconds = -1 },
            Pty = { ReadDefaultMaxBytes = -1 },
        };

        var shell = new ShellTool(unlimited, null!, null!).Definition;
        var pty = new PtyReadTool(null!, unlimited).Definition;

        Assert.Contains("no timeout by default; no ceiling on timeout_seconds.", shell.ParametersJsonSchema);
        Assert.Contains("(default: no limit (all new output))", pty.ParametersJsonSchema);

        using var shellDocument = JsonDocument.Parse(shell.ParametersJsonSchema);
        Assert.Equal("object", shellDocument.RootElement.GetProperty("type").GetString());
        using var ptyDocument = JsonDocument.Parse(pty.ParametersJsonSchema);
        Assert.Equal("object", ptyDocument.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public void HandwrittenTools_All_Rendered_NoPlaceholdersLeft_ValidSchema()
    {
        // Все файловые/shell-тулзы с плейсхолдерами: рендер не оставляет
        // плейсхолдеров и сохраняет валидный JSON. Сервисы не нужны —
        // Definition их не трогает.
        var limits = new ToolLimitsOptions();
        ITool[] tools =
        [
            new ReadFileTool(limits),
            new GrepTool(limits),
            new WriteFileTool(),
            new EditFileTool(limits),
            new OutputSearch(null!),
            new PtyStartTool(null!, null!),
            new PtySendTool(null!),
            new PtyReadTool(null!, limits),
            new ShellTool(limits, null!, null!),
        ];

        foreach (var tool in tools)
        {
            Assert.DoesNotContain("{{", tool.Definition.Description);
            Assert.DoesNotContain("{{", tool.Definition.ParametersJsonSchema);
            using var document = JsonDocument.Parse(tool.Definition.ParametersJsonSchema);
            Assert.Equal("object", document.RootElement.GetProperty("type").GetString());
        }

        // read_file/grep — плейсхолдеры из настроек отрендерились числами.
        var read = new ReadFileTool(limits).Definition;
        Assert.Contains("only files up to 8 KB are read whole", read.Description);
        var grep = new GrepTool(limits).Definition;
        Assert.Contains("up to 100 matches, 8000 characters", grep.Description);
    }
}
