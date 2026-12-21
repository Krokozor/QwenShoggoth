using System.Text.RegularExpressions;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Guard-тесты неявных контрактов C# ↔ workspace.js (CONSOLIDATION, Фаза 0):
/// атрибуты <c>data-*</c> нод и API <c>window.workspace</c>. Переименование
/// на одной стороне молча ломало бы канву (рёбра, раскладку, пресеты) —
/// как это уже было с ключами localStorage. Тесты статически читают
/// Razor/C# и workspace.js и сверяют обе стороны.
/// </summary>
public class WorkspaceJsContractTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !dir.EnumerateFiles("*.slnx").Any()
               && !dir.EnumerateFiles("*.sln").Any())
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ReadHostFile(params string[] parts)
    {
        var path = Path.Combine(RepoRoot(), "src", "Shoggoth.Host", Path.Combine(parts));
        Assert.True(File.Exists(path), $"Файл не найден: {path}");
        return File.ReadAllText(path);
    }

    private static string ReadWorkspaceJs() => ReadHostFile("wwwroot", "workspace.js");

    [Theory]
    // Атрибут в разметке WorkspaceNode.razor — форма чтения в workspace.js.
    [InlineData("data-agent-id", "dataset.agentId")]
    [InlineData("data-parent", "dataset.parent")]
    [InlineData("data-flow-in", "dataset.flowIn")]
    [InlineData("data-state", "data-state")]
    [InlineData("data-auto-x", "dataset.autoX")]
    [InlineData("data-auto-y", "dataset.autoY")]
    public void NodeAttribute_IsRenderedAndRead(string attribute, string jsForm)
    {
        Assert.Contains(attribute, ReadHostFile("Components", "WorkspaceNode.razor"));
        Assert.Contains(jsForm, ReadWorkspaceJs());
    }

    [Fact]
    public void EveryWorkspaceApiCalledFromRazor_IsDefinedInJs()
    {
        var components = Directory.EnumerateFiles(
            Path.Combine(RepoRoot(), "src", "Shoggoth.Host", "Components"),
            "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".razor") || p.EndsWith(".cs"));

        var called = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in components)
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "\"workspace\\.([A-Za-z]+)\""))
            {
                called.Add(match.Groups[1].Value);
            }
        }

        Assert.NotEmpty(called);

        var js = ReadWorkspaceJs().Replace("\r\n", "\n", StringComparison.Ordinal);
        var blockStart = js.IndexOf("window.workspace = {", StringComparison.Ordinal);
        Assert.True(blockStart >= 0, "Блок window.workspace = { ... } не найден в workspace.js");
        // Конец блока — именно "    };\n})();": внутри блока есть и
        // "};" (возвращаемый объект getBg), поэтому по первому "};" нельзя.
        var blockEnd = js.IndexOf("    };\n})();", blockStart, StringComparison.Ordinal);
        Assert.True(blockEnd > blockStart, "Конец блока window.workspace не найден");
        var block = js[blockStart..blockEnd];

        foreach (var name in called.OrderBy(n => n))
        {
            Assert.True(
                Regex.IsMatch(block, $"(?m)^\\s*{Regex.Escape(name)}\\s*\\(")
                    || Regex.IsMatch(block, $"(?m)^\\s*{Regex.Escape(name)}\\s*,"),
                $"workspace.{name} вызывается из Razor/C#, но не определён в window.workspace");
        }
    }
}
