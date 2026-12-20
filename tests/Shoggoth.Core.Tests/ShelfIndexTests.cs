using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Индекс полок в системном промпте (порт ToolGroupIndex из QwenPlayground):
/// неактивная группа — полный прозаический промпт, активная — список тулов.
/// </summary>
public class ShelfIndexTests
{
    private static ToolDefinition Def(string name, ToolGroup? group) =>
        new() { Name = name, Description = "", Group = group };

    [Fact]
    public void Render_NoActiveShelves_ShowsFullDescriptions()
    {
        var rendered = ShelfIndex.Render([], []);

        Assert.Contains("# Tool groups (shelves)", rendered);
        Assert.Contains("activate_shelf", rendered);
        Assert.Contains("| browser | inactive |", rendered);
        Assert.Contains(ShelfCatalog.Descriptions[ToolGroup.Browser], rendered);
        Assert.Contains("| roslyn | inactive |", rendered);
    }

    [Fact]
    public void Render_ActiveShelf_ListsItsToolsSorted()
    {
        var definitions = new[]
        {
            Def("browser_click", ToolGroup.Browser),
            Def("browser_navigate", ToolGroup.Browser),
            Def("core_tool", null),
        };

        var rendered = ShelfIndex.Render(["Browser"], definitions);

        Assert.Contains("| browser | active | its 2 tools are in your prompt: browser_click, browser_navigate.", rendered);
        Assert.Contains("| roslyn | inactive |", rendered);
    }

    [Fact]
    public void Render_ActiveMatch_IsCaseInsensitive()
    {
        var rendered = ShelfIndex.Render(["roslyn"], [Def("csharp_search", ToolGroup.Roslyn)]);

        Assert.Contains("| roslyn | active | its 1 tools are in your prompt: csharp_search.", rendered);
    }

    [Fact]
    public void Render_ActiveShelfWithoutDefinitions_ShowsZeroTools()
    {
        var rendered = ShelfIndex.Render(["Browser"], []);

        Assert.Contains("| browser | active | its 0 tools are in your prompt:", rendered);
    }

    [Fact]
    public void Render_DescriptionContainsNoPipeSeparator()
    {
        // '|' — разделитель ячеек таблицы; проза каталога его не содержит.
        var rendered = ShelfIndex.Render([], []);
        foreach (var line in rendered.Split('\n'))
        {
            if (line.StartsWith("| browser | inactive"))
            {
                Assert.Equal(4, line.Count(c => c == '|'));
            }
        }
    }
}
