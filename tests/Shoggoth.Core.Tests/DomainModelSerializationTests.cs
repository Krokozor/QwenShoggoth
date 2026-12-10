using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Round-trip доменных моделей через JSON (то, что делают сторы):
/// TaskCard с AgentId, DomainEvent, enum-строки. Ловит проблемы сериализации
/// record struct'ов и required-членов до того, как они сломают хранилище.
/// </summary>
public class DomainModelSerializationTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public void TaskCard_RoundTrip_WithAgentId()
    {
        var agentId = AgentId.New();
        var card = new TaskCard
        {
            Id = "T-1",
            Title = "Smoke",
            Status = TaskStatus.InProgress,
            Assignee = agentId,
            MergePolicy = MergePolicy.Human,
        };

        var restored = JsonSerializer.Deserialize<TaskCard>(
            JsonSerializer.Serialize(card, Options), Options);

        Assert.NotNull(restored);
        Assert.Equal("T-1", restored!.Id);
        Assert.Equal(TaskStatus.InProgress, restored.Status);
        Assert.Equal(agentId, restored.Assignee);
        Assert.Equal(MergePolicy.Human, restored.MergePolicy);
    }

    [Fact]
    public void TaskCard_RoundTrip_WithoutAssignee()
    {
        var card = new TaskCard { Id = "T-2" };

        var restored = JsonSerializer.Deserialize<TaskCard>(
            JsonSerializer.Serialize(card, Options), Options);

        Assert.NotNull(restored);
        Assert.Null(restored!.Assignee);
        Assert.Equal(TaskStatus.Backlog, restored.Status);
        Assert.Equal(MergePolicy.Director, restored.MergePolicy);
    }

    [Fact]
    public void DomainEvent_RoundTrip()
    {
        var ev = new DomainEvent
        {
            Seq = 42,
            Type = "task.created",
            PayloadJson = "{\"id\":\"T-1\"}",
            Actor = "director",
        };

        var restored = JsonSerializer.Deserialize<DomainEvent>(
            JsonSerializer.Serialize(ev, Options), Options);

        Assert.NotNull(restored);
        Assert.Equal(42, restored!.Seq);
        Assert.Equal("task.created", restored.Type);
        Assert.Equal("director", restored.Actor);
    }

    [Fact]
    public void AgentId_New_IsShortAndUnique()
    {
        var a = AgentId.New();
        var b = AgentId.New();

        Assert.Equal(8, a.Value.Length);
        Assert.NotEqual(a, b);
    }
}