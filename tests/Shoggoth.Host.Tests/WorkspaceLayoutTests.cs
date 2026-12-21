using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Чистая раскладка «Пространства» (Фаза 0 WORKSPACE_DECOMPOSE): вынос
/// Layout() из Workspace.razor в WorkspaceLayout без изменения поведения.
/// </summary>
public class WorkspaceLayoutTests
{
    private static WorkspaceLayout.Node N(string id, string? parent = null) => new(id, parent);

    [Fact]
    public void SingleRoot_SitsAtOrigin()
    {
        var nodes = new[] { N("a") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[0].AutoX);
        Assert.Equal(0, nodes[0].AutoY);
    }

    [Fact]
    public void Chain_ParentCenteredOverChild_ChildOneLevelDown()
    {
        var nodes = new[] { N("parent"), N("child", "parent") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[1].AutoX); // единственный лист — первый слот
        Assert.Equal(WorkspaceLayout.LevelHeight, nodes[1].AutoY);
        Assert.Equal(0, nodes[0].AutoX); // родитель над ребёнком
        Assert.Equal(0, nodes[0].AutoY);
    }

    [Fact]
    public void Siblings_GetDistinctSlots_ParentCenteredBetweenFirstAndLast()
    {
        var nodes = new[] { N("parent"), N("a", "parent"), N("b", "parent"), N("c", "parent") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[1].AutoX);
        Assert.Equal(WorkspaceLayout.SlotWidth, nodes[2].AutoX);
        Assert.Equal(2 * WorkspaceLayout.SlotWidth, nodes[3].AutoX);
        Assert.Equal(WorkspaceLayout.SlotWidth, nodes[0].AutoX); // (0 + 2*slot) / 2
    }

    [Fact]
    public void TwoRoots_LeavesNumberedInOrder_AcrossTrees()
    {
        var nodes = new[] { N("r1"), N("c1", "r1"), N("r2"), N("c2", "r2") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[1].AutoX);
        Assert.Equal(WorkspaceLayout.SlotWidth, nodes[3].AutoX);
        Assert.Equal(0, nodes[0].AutoX);
        Assert.Equal(WorkspaceLayout.SlotWidth, nodes[2].AutoX);
    }

    [Fact]
    public void MissingParent_TreatedAsRoot()
    {
        var nodes = new[] { N("orphan", "ghost") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[0].AutoX);
        Assert.Equal(0, nodes[0].AutoY);
    }

    [Fact]
    public void SelfParent_TreatedAsRoot()
    {
        var nodes = new[] { N("self", "self") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[0].AutoX);
        Assert.Equal(0, nodes[0].AutoY);
    }

    [Fact]
    public void DeepTree_DepthIsLevel()
    {
        var nodes = new[] { N("a"), N("b", "a"), N("c", "b") };
        WorkspaceLayout.Assign(nodes);
        Assert.Equal(0, nodes[0].AutoY);
        Assert.Equal(WorkspaceLayout.LevelHeight, nodes[1].AutoY);
        Assert.Equal(2 * WorkspaceLayout.LevelHeight, nodes[2].AutoY);
        Assert.Equal(0, nodes[0].AutoX);
        Assert.Equal(0, nodes[1].AutoX);
    }

    [Fact]
    public void DuplicateIds_Throw()
    {
        var nodes = new[] { N("a"), N("a") };
        Assert.Throws<ArgumentException>(() => WorkspaceLayout.Assign(nodes));
    }

    [Fact]
    public void Empty_IsNoOp()
    {
        WorkspaceLayout.Assign([]);
    }
}
