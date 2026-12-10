using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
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

    [Fact]
    public void ChatMessage_RoundTrip_SignatureFields()
    {
        // CHAT_STYLE_EDGES (волна 2): From/ServerId/Model переживают
        // round-trip history.jsonl (подписи «от {имя}»/«модель@слот»).
        var msg = new ChatMessage
        {
            Id = 7,
            Role = ChatRole.Assistant,
            Content = "hi",
            From = "human",
            ServerId = "slot-2",
            Model = "qwen",
        };

        var restored = JsonSerializer.Deserialize<ChatMessage>(
            JsonSerializer.Serialize(msg, Options), Options);

        Assert.NotNull(restored);
        Assert.Equal("human", restored!.From);
        Assert.Equal("slot-2", restored.ServerId);
        Assert.Equal("qwen", restored.Model);
    }

    [Fact]
    public void ChatMessage_OldHistory_MissingSignatureFields_Null()
    {
        // Старая история (полей не было): null — UI деградирует мягко
        // (подпись «агент»/«user» вместо точной).
        var restored = JsonSerializer.Deserialize<ChatMessage>(
            """{"id":3,"role":"User","content":"old"}""", Options);

        Assert.NotNull(restored);
        Assert.Null(restored!.From);
        Assert.Null(restored.ServerId);
        Assert.Null(restored.Model);
        Assert.Null(restored.Attachments); // MULTIMODAL: поле новое — null
    }

    [Fact]
    public void ChatMessage_RoundTrip_Attachments()
    {
        // MULTIMODAL (волна 1): вложения переживают round-trip history.jsonl
        // ссылкой (path/mime/size), не base64.
        var msg = new ChatMessage
        {
            Id = 5,
            Role = ChatRole.User,
            Content = "смотри",
            Attachments =
            [
                new ChatAttachment
                {
                    Path = "agents/a/uploads/x.png",
                    Mime = "image/png",
                    SizeBytes = 123,
                    Caption = "x.png",
                },
            ],
        };

        var restored = JsonSerializer.Deserialize<ChatMessage>(
            JsonSerializer.Serialize(msg, Options), Options);

        Assert.NotNull(restored);
        Assert.NotNull(restored!.Attachments);
        Assert.Single(restored.Attachments!);
        Assert.Equal("agents/a/uploads/x.png", restored.Attachments![0].Path);
        Assert.Equal("image/png", restored.Attachments![0].Mime);
        Assert.Equal(123, restored.Attachments![0].SizeBytes);
        Assert.Equal("x.png", restored.Attachments![0].Caption);
    }

    [Fact]
    public void InboxMessage_RoundTrip_WithAttachments()
    {
        var msg = new InboxMessage("текст", "human", DateTimeOffset.UtcNow)
        {
            Attachments =
            [
                new ChatAttachment { Path = "agents/a/uploads/x.png", Mime = "image/png", SizeBytes = 1 },
            ],
        };

        var restored = JsonSerializer.Deserialize<InboxMessage>(
            JsonSerializer.Serialize(msg, Options), Options);

        Assert.NotNull(restored);
        Assert.NotNull(restored!.Attachments);
        Assert.Single(restored.Attachments!);
        Assert.Equal("agents/a/uploads/x.png", restored.Attachments![0].Path);
    }

    [Fact]
    public void InboxMessage_OldJson_NoAttachments_Null()
    {
        // Старый inbox.jsonl (поля не было): Attachments — null.
        var restored = JsonSerializer.Deserialize<InboxMessage>(
            """{"Text":"t","From":"human","ReceivedAt":"2026-01-01T00:00:00Z"}""", Options);

        Assert.NotNull(restored);
        Assert.Null(restored!.Attachments);
    }
}