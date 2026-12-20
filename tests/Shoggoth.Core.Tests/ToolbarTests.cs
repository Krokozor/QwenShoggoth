using Shoggoth.Core.Toolbar;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// TOOLBAR_WIDGETS: резолв реестра (дефолты + переопределения конфига) и
/// хранение config/toolbar.json (round-trip, битый/отсутствующий файл →
/// дефолты). Контракт «удаление скрывает»: запись Visible=false исключает
/// виджет из видимого списка (иначе фолбэк на дефолт возвращал бы его в хедер).
/// </summary>
public class ToolbarTests
{
    [Fact]
    public void Resolve_NoConfig_ReturnsRegistryDefaults()
    {
        var resolved = ToolbarWidgetRegistry.Resolve(ToolbarWidgetRegistry.WorkspaceNode, null);

        Assert.Equal(8, resolved.Count);
        Assert.Equal(new[] { "attention", "state", "slot" },
            resolved.Where(w => w.Side == ToolbarSide.Left).Select(w => w.Descriptor.Id));
        Assert.Equal(new[] { "browser", "menu", "collapse", "openchat" },
            resolved.Where(w => w.Side == ToolbarSide.Right && w.Visible).Select(w => w.Descriptor.Id));
        // «Приоритеты (быстрые)» — опция: по дефолту выключен, остальные видны.
        Assert.False(resolved.Single(w => w.Descriptor.Id == "priorities").Visible);
        Assert.All(resolved.Where(w => w.Descriptor.Id != "priorities"), w => Assert.True(w.Visible));
    }

    [Fact]
    public void Resolve_ConfigOverride_ChangesSideVisibleOrder()
    {
        var config = new ToolbarConfig();
        config.Widgets.Add(new ToolbarWidgetEntry
        {
            Surface = ToolbarWidgetRegistry.WorkspaceNode, Id = "state",
            Side = ToolbarSide.Right, Visible = true, Order = 100,
        });
        config.Widgets.Add(new ToolbarWidgetEntry
        {
            Surface = ToolbarWidgetRegistry.WorkspaceNode, Id = "menu",
            Side = ToolbarSide.Left, Visible = true, Order = 10,
        });
        config.Widgets.Add(new ToolbarWidgetEntry
        {
            Surface = ToolbarWidgetRegistry.WorkspaceNode, Id = "browser",
            Visible = false,
        });

        var resolved = ToolbarWidgetRegistry.Resolve(ToolbarWidgetRegistry.WorkspaceNode, config);

        Assert.Equal(new[] { "attention", "slot", "menu" },
            resolved.Where(w => w.Side == ToolbarSide.Left && w.Visible)
                .Select(w => w.Descriptor.Id));
        Assert.Equal(new[] { "collapse", "openchat", "state" },
            resolved.Where(w => w.Side == ToolbarSide.Right && w.Visible)
                .Select(w => w.Descriptor.Id));
        Assert.False(resolved.Single(w => w.Descriptor.Id == "browser").Visible);
    }

    [Fact]
    public void Resolve_UnknownSurface_ReturnsEmpty()
    {
        Assert.Empty(ToolbarWidgetRegistry.Resolve("no-such-surface", null));
    }

    [Fact]
    public void ToolbarStore_SaveLoad_RoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"toolbar-{Guid.NewGuid():N}.json");
        try
        {
            var config = new ToolbarConfig();
            config.Widgets.Add(new ToolbarWidgetEntry
            {
                Surface = "workspace-node", Id = "state",
                Side = ToolbarSide.Right, Visible = false, Order = 3,
            });
            ToolbarStore.Save(path, config);

            var loaded = ToolbarStore.Load(path);

            var entry = Assert.Single(loaded.Widgets);
            Assert.Equal("workspace-node", entry.Surface);
            Assert.Equal("state", entry.Id);
            Assert.Equal(ToolbarSide.Right, entry.Side);
            Assert.False(entry.Visible);
            Assert.Equal(3, entry.Order);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ToolbarStore_BrokenFile_ReturnsDefaultsAndWarns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"toolbar-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            string? warning = null;

            var loaded = ToolbarStore.Load(path, w => warning = w);

            Assert.Empty(loaded.Widgets);
            Assert.NotNull(warning);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ToolbarStore_MissingFile_ReturnsDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), $"toolbar-{Guid.NewGuid():N}.json");
        Assert.False(File.Exists(path));

        var loaded = ToolbarStore.Load(path);

        Assert.Empty(loaded.Widgets);
    }
}