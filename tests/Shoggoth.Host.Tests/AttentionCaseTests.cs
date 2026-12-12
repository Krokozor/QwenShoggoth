using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Host.Tests;

public class AttentionCaseTests
{
    [Fact]
    public void Capture_OnlyExportsTheSelectedTaskAndPreservesCurrentFailure()
    {
        var card = new TaskCard
        {
            Id = "private-task", Status = TaskStatus.InProgress,
            Assignee = new AgentId("private-agent"), Description = "private-description",
        };
        var session = new AgentSession
        {
            Agent = new Agent { Id = card.Assignee.Value, Name = "private", ProfileId = "dev", CurrentTaskId = card.Id },
            Profile = new AgentProfile { Id = "dev" },
            LastError = "private-error", LastErrorAt = card.CreatedAt.AddSeconds(1),
        };
        List<DomainEvent> history =
        [
            new() { Type = DomainEventTypes.TaskCreated, PayloadJson = JsonSerializer.Serialize(card), Timestamp = card.CreatedAt },
            new() { Type = DomainEventTypes.AgentTurnFailed, Timestamp = session.LastErrorAt.Value,
                PayloadJson = """{"task":"private-task","error":"private-error","agent":"private-agent"}""" },
            new() { Type = DomainEventTypes.TaskAssigned, PayloadJson = """{"task":"other"}""" },
            new() { Type = DomainEventTypes.TaskUpdated, PayloadJson = "{" },
        ];
        card.Priority = 5;
        card.UpdatedAt = card.CreatedAt.AddSeconds(2);
        void RecordUpdate() => history.Add(new DomainEvent
        {
            Type = DomainEventTypes.TaskUpdated, PayloadJson = JsonSerializer.Serialize(card),
            Timestamp = card.CreatedAt.AddSeconds(2),
        });
        RecordUpdate();
        var example = AttentionCase.Capture(card, session, history, AttentionKind.Failure);
        var json = example.Export();
        Assert.DoesNotContain("private", json);
        var loaded = AttentionCase.Parse(json);
        Assert.Equal(3, loaded.Steps.Length);
        var replay = Assert.IsType<TaskAttention>(loaded.Run());
        Assert.Equal(AttentionKind.Failure, replay.Kind);
        Assert.Equal(1, replay.Failures);
        Assert.Equal(5, replay.Card.Priority);
        Assert.True(replay.Card.UpdatedAt > replay.Card.CreatedAt);

        card.AcceptanceCriteria = "private-change";
        RecordUpdate();
        Assert.Null(AttentionCase.Capture(card, session, history, null).Run());
        Assert.Equal(AttentionKind.Failure, loaded.Run()?.Kind);
    }

    public static IEnumerable<object[]> Examples()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "AttentionCases");
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            yield return [Path.GetFileName(file)];
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void SavedCases_ReplayWithTheProductionDashboard(string filename)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "AttentionCases", filename);
        var example = AttentionCase.Parse(File.ReadAllText(path));
        Assert.Equal(example.Expected, example.Run()?.Kind);
    }

    [Fact]
    public void Parse_HonorsTheSameByteLimitAsFileUpload()
    {
        const string valid = """{"Version":1,"Status":"Review","Policy":"Human","Expected":null,"Steps":[]}""";
        var atLimit = valid.PadRight(AttentionCase.MaxBytes);
        Assert.Equal(TaskStatus.Review, AttentionCase.Parse(atLimit).Status);
        Assert.Throws<JsonException>(() => AttentionCase.Parse(atLimit + " "));
    }

    [Theory]
    [InlineData("""{"Version":1,"Status":"InProgress,Review","Policy":"Human","Expected":null,"Steps":[]}""")]
    [InlineData("""{"Version":1,"Status":"Review","Policy":"Director,Human","Expected":null,"Steps":[]}""")]
    [InlineData("""{"Version":1,"Status":"Review","Policy":"Human","Expected":"Blocked,Failure","Steps":[]}""")]
    [InlineData("""{"Version":1,"Status":"Review","Status":"Done","Policy":"Human","Expected":null,"Steps":[]}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"Version":2,"Status":"Blocked","Steps":[]}""")]
    [InlineData("""{"Version":1,"Status":"Blocked","Expected":null,"Steps":[null]}""")]
    public void InvalidCasesAreRejected(string json) =>
        Assert.Throws<JsonException>(() => AttentionCase.Parse(json));
}
