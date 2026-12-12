using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host.Tests;

public class TaskAttentionTests
{
    private static DomainEvent Event(string type, string json) => new() { Type = type, PayloadJson = json };

    [Fact]
    public void Overview_UsesCurrentStageAndExplicitApproval()
    {
        TaskCard[] tasks =
        [
            new() { Id = "T-1", Status = TaskStatus.Review, MergePolicy = MergePolicy.Human },
            new() { Id = "T-2", Status = TaskStatus.Blocked },
            new() { Id = "T-12", Status = TaskStatus.Review, MergePolicy = MergePolicy.Human },
            new() { Id = "T-3", Status = TaskStatus.Review, Priority = 1 },
            new() { Id = "T-4", Status = TaskStatus.Done },
            new() { Id = "T-5", Status = TaskStatus.Backlog },
        ];
        DomainEvent[] history =
        [
            Event(DomainEventTypes.ReviewApprovedAwaitingHuman, """{"task":"T-1"}"""),
            Event(DomainEventTypes.TaskStatusChanged, """{"task":"T-1","to":"Review"}"""),
            Event(DomainEventTypes.ReviewApprovedAwaitingHuman, """{"task":"T-12"}"""),
            Event(DomainEventTypes.TaskStatusChanged, """{"task":"T-2","to":"Blocked","reason":"выбор базы"}"""),
            Event(DomainEventTypes.TaskStatusChanged, "{broken"),
        ];

        var rows = TaskAttention.Build(tasks, [], history);

        Assert.Equal(["T-12", "T-2", "T-3", "T-1"], rows.Select(r => r.Card.Id));
        Assert.Equal(AttentionKind.ManualMerge, rows[0].Kind);
        Assert.Equal("выбор базы", rows[1].Detail);
        Assert.Equal(AttentionKind.Review, rows[3].Kind);
    }

    [Fact]
    public void Failure_RequiresCurrentAssigneeAndUnresolvedError()
    {
        var id = new AgentId("worker");
        var card = new TaskCard { Id = "T", Assignee = id, Status = TaskStatus.InProgress };
        var session = new AgentSession
        {
            Agent = new Agent { Id = id, Name = "Dev", ProfileId = "dev", CurrentTaskId = "T" },
            Profile = new AgentProfile { Id = "dev" },
            LastError = "timeout", LastErrorAt = card.CreatedAt.AddSeconds(5),
        };
        var failure = Event(DomainEventTypes.AgentTurnFailed,
            """{"task":"T","agent":"worker","error":"timeout","lastTool":"shell"}""");
        DomainEvent[] history =
        [
            failure,
            Event(DomainEventTypes.TaskAssigned, """{"task":"T","assignee":"worker"}"""),
            failure, failure,
        ];

        var item = Assert.Single(TaskAttention.Build([card], [session], history));
        Assert.Equal(AttentionKind.Failure, item.Kind);
        Assert.Equal(2, item.Failures);
        Assert.Contains("shell", item.Detail);
        session.Agent.CurrentTaskId = "other";
        Assert.Empty(TaskAttention.Build([card], [session], history));
        session.Agent.CurrentTaskId = "T";
        session.Agent.State = AgentState.Running;
        Assert.Empty(TaskAttention.Build([card], [session], history));
        session.Agent.State = AgentState.Idle;
        session.LastError = null;
        Assert.Empty(TaskAttention.Build([card], [session], history));
    }
}
