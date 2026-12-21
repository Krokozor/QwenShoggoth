using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Защита реестра ключей localStorage «Пространства» от дрейфа:
/// значения — контракт с workspace.js / scroll.js, переименование в одном
/// месте молча ломает другую сторону. Фаза 0 WORKSPACE_DECOMPOSE.
/// </summary>
public class WorkspaceStorageKeysTests
{
    [Theory]
    [InlineData("agent-1", "shoggoth.chat.lock.agent-1")]
    [InlineData("", "shoggoth.chat.lock.")]
    public void ChatLock_FormatIsStable(string agentId, string expected)
        => Assert.Equal(expected, WorkspaceStorageKeys.ChatLock(agentId));

    [Theory]
    [InlineData("agent-1", "shoggoth.chat.draft.agent-1")]
    [InlineData("", "shoggoth.chat.draft.")]
    public void Draft_FormatIsStable(string agentId, string expected)
        => Assert.Equal(expected, WorkspaceStorageKeys.Draft(agentId));

    [Theory]
    [InlineData("shoggoth.rail.kanban-mode-v1", nameof(WorkspaceStorageKeys.KanbanMode))]
    [InlineData("shoggoth.workspace-layout-v1", nameof(WorkspaceStorageKeys.Layout))]
    [InlineData("shoggoth.workspace-layout-prev-v1", nameof(WorkspaceStorageKeys.LayoutPrev))]
    [InlineData("shoggoth.workspace-edge-style-v1", nameof(WorkspaceStorageKeys.EdgeStyle))]
    [InlineData("shoggoth.workspace-spawn-v1", nameof(WorkspaceStorageKeys.SpawnStyle))]
    [InlineData("shoggoth.workspace-anim-v1", nameof(WorkspaceStorageKeys.AnimEnabled))]
    [InlineData("shoggoth.workspace-squirm-eco-v1", nameof(WorkspaceStorageKeys.SquirmEco))]
    [InlineData("shoggoth.workspace-bg-v1", nameof(WorkspaceStorageKeys.Background))]
    [InlineData("shoggoth.workspace-sep-v1", nameof(WorkspaceStorageKeys.NodeSep))]
    [InlineData("shoggoth.ui-prefs-v1", nameof(WorkspaceStorageKeys.UiPrefsMirror))]
    public void Constant_ValuesAreStable(string expected, string constantName)
    {
        var field = typeof(WorkspaceStorageKeys).GetField(constantName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        Assert.NotNull(field);
        Assert.Equal(expected, field!.GetValue(null));
    }

    [Fact]
    public void UiPrefsMirror_MatchesUiPrefsStorageKey()
        => Assert.Equal(UiPrefs.StorageKey, WorkspaceStorageKeys.UiPrefsMirror);
}
