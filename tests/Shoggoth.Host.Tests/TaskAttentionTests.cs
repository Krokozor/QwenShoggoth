using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Serialization;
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

    [Theory]
    [InlineData("priority", true)]
    [InlineData("title", true)]
    [InlineData("description", false)]
    [InlineData("criteria", false)]
    [InlineData("version", false)]
    public void CardUpdate_OnlyChangedRequirementsInvalidateApproval(string field, bool keepApproval)
    {
        var card = new TaskCard
        {
            Id = "T-1", Status = TaskStatus.Review, MergePolicy = MergePolicy.Human,
            Description = "implement search", AcceptanceCriteria = "works offline", DescriptionVersionId = "v1",
        };
        var created = Snapshot(DomainEventTypes.TaskCreated, card);
        var approval = Event(DomainEventTypes.ReviewApprovedAwaitingHuman, """{"task":"T-1"}""");
        switch (field)
        {
            case "priority": card.Priority = 9; break;
            case "title": card.Title = "Search"; break;
            case "description": card.Description = "implement export"; break;
            case "criteria": card.AcceptanceCriteria = "works online"; break;
            case "version": card.DescriptionVersionId = "v2"; break;
        }
        var update = Snapshot(DomainEventTypes.TaskUpdated, card);

        var item = Assert.Single(TaskAttention.Build([card], [], [created, approval, update]));
        Assert.Equal(keepApproval ? AttentionKind.ManualMerge : AttentionKind.Review, item.Kind);
    }

    [Theory]
    [InlineData(DomainEventTypes.TaskAssigned)]
    [InlineData(DomainEventTypes.TaskStatusChanged)]
    [InlineData(DomainEventTypes.TaskDescriptionVersioned)]
    [InlineData(DomainEventTypes.TaskUpdated)]
    public void PriorityEdit_PreservesFailureUntilNextAttempt(string boundary)
    {
        var id = new AgentId("worker");
        var card = new TaskCard { Id = "T", Assignee = id, Status = TaskStatus.InProgress };
        var session = new AgentSession
        {
            Agent = new Agent { Id = id, Name = "Dev", ProfileId = "dev", CurrentTaskId = card.Id },
            Profile = new AgentProfile { Id = "dev" },
            LastError = "timeout", LastErrorAt = card.CreatedAt.AddSeconds(5),
        };
        var failure = Event(DomainEventTypes.AgentTurnFailed,
            """{"task":"T","agent":"worker","error":"timeout","lastTool":"shell"}""");
        failure.Timestamp = session.LastErrorAt.Value;
        var created = Snapshot(DomainEventTypes.TaskCreated, card);
        card.Priority = 8;
        card.UpdatedAt = card.CreatedAt.AddSeconds(10);
        var priority = Snapshot(DomainEventTypes.TaskUpdated, card);
        List<DomainEvent> history = [created, failure, failure, priority];

        var item = Assert.Single(TaskAttention.Build([card], [session], history));
        Assert.Equal(2, item.Failures);
        Assert.Contains("shell", item.Detail);

        // Агент и текст ошибки те же, но теперь это уже предыдущая попытка.
        if (boundary == DomainEventTypes.TaskUpdated) card.AcceptanceCriteria = "new criteria";
        var next = boundary == DomainEventTypes.TaskUpdated
            ? Snapshot(boundary, card)
            : Event(boundary, """{"task":"T","assignee":"worker","to":"InProgress"}""");
        next.Timestamp = card.CreatedAt.AddSeconds(15);
        history.Add(next);
        Assert.Empty(TaskAttention.Build([card], [session], history));

        session.LastErrorAt = next.Timestamp.AddSeconds(1);
        var current = Assert.Single(TaskAttention.Build([card], [session], history));
        Assert.Equal(0, current.Failures);
        Assert.Equal("timeout", current.Detail);
    }

    private static DomainEvent Snapshot(string type, TaskCard card) => new()
    {
        Type = type, Timestamp = card.UpdatedAt ?? card.CreatedAt,
        PayloadJson = JsonSerializer.Serialize(card, DomainJson.Options),
    };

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
