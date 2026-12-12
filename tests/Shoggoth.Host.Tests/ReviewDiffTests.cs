using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Host.Components;

namespace Shoggoth.Host.Tests;

public class ReviewDiffTests
{
    [Fact]
    public void AgentDiff_UsesCurrentAssigneeAndTaskAsMergeTarget()
    {
        var card = new TaskCard { Id = "T-1", Assignee = new AgentId("anna") };
        var first = ReviewDiff.ForAgent(card);
        card.Assignee = new AgentId("max");

        Assert.Equal("task/T-1...agents/T-1/anna", first?.Range);
        Assert.Equal("task/T-1...agents/T-1/max", ReviewDiff.ForAgent(card)?.Range);
    }

    [Fact]
    public void UnassignedTask_OnlyHasTaskDiffAgainstConfiguredBase()
    {
        var card = new TaskCard { Id = "T-12" };

        Assert.Null(ReviewDiff.ForAgent(card));
        Assert.Equal("release...task/T-12", ReviewDiff.ForTask(card, "release").Range);
    }
}
