using Shoggoth.Core.Runtime;
using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Формат `data-flow-in` (Фаза 0 WORKSPACE_DECOMPOSE): вынос пяти
/// одинаковых LINQ-циклов из Rebuild() в WorkspaceFlow.
/// </summary>
public class WorkspaceFlowTests
{
    private static AgentLink Link(string from, string to, long epochMs)
        => new(from, to, DateTimeOffset.FromUnixTimeMilliseconds(epochMs));

    [Fact]
    public void NoLinks_EmptyString()
        => Assert.Equal("", WorkspaceFlow.FlowInFor([], "target"));

    [Fact]
    public void FiltersByTarget_AndFormatsFromColonEpochMs()
    {
        var links = new[]
        {
            Link("director", "worker", 1_700_000_000_000),
            Link("director", "other", 1_700_000_001_000),
            Link("worker", "director", 1_700_000_002_000),
        };
        Assert.Equal("director:1700000000000", WorkspaceFlow.FlowInFor(links, "worker"));
    }

    [Fact]
    public void MultipleSources_PreserveLinkOrder_CommaJoined()
    {
        var links = new[]
        {
            Link("a", "target", 10),
            Link("b", "target", 20),
            Link("c", "target", 30),
        };
        Assert.Equal("a:10,b:20,c:30", WorkspaceFlow.FlowInFor(links, "target"));
    }
}
