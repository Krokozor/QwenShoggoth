using System.Globalization;
using System.Text.Json;
using Shoggoth.Core.Background;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Wire-контракт payload'а джобы «kanban-beautify» (BACKGROUND_JOBS.md): UI
/// (KanbanV2/TaskDetailsV2) сериализует camelCase {cardId, instruction,
/// reroll, baseVersion} и ставит джобу в очередь; <see cref="V2KanbanBeautifyJobType"/>
/// её читает. Формат переживает рестарты (data/background/) и снос V1-канбана —
/// тесты фиксируют и форму producer'а, и разбор consumer'а (страховка рефакторинга).
/// </summary>
public class BeautifyPayloadContractTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_beautify_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly V2KanbanService _service;

    public BeautifyPayloadContractTests()
    {
        _service = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }

    /// <summary>Ровно тот JSON, который UI сериализует в Beautify().</summary>
    private static string UiPayload(int cardId, string instruction, bool reroll, string? baseVersion) => string.Format(
        CultureInfo.InvariantCulture,
        "{{\"cardId\":{0},\"instruction\":\"{1}\",\"reroll\":{2},\"baseVersion\":{3}}}",
        cardId,
        instruction,
        reroll ? "true" : "false",
        baseVersion is null ? "null" : $"\"{baseVersion}\"");

    private static BackgroundJob Job(string payloadJson, string instruction = "Разверни подробно") => new()
    {
        Id = "bg-0001",
        Type = V2KanbanBeautifyJobType.TypeId,
        PayloadJson = payloadJson,
        Steps = [new BackgroundJobStep { Instruction = instruction }],
    };

    [Fact]
    public void UiCamelCasePayload_BuildPrompt_ReadsActiveDescription()
    {
        var card = _service.Create("Короткая идея", Actors.Human);
        var job = Job(UiPayload(card.Id, "Разверни подробно", reroll: false, baseVersion: null));

        var prompt = new V2KanbanBeautifyJobType(_service)
            .BuildPrompt(job, 0, job.Steps[0], "", new BackgroundJobTypeOptions());

        Assert.Contains("Короткая идея", prompt);
        Assert.Contains("Разверни подробно", prompt);
    }

    [Fact]
    public void UiCamelCasePayload_Reroll_ReadsBaseVersion_NotActive()
    {
        var card = _service.Create("Версия один", Actors.Human);
        _service.AddDescriptionVersion(card.Id, "Версия два", Actors.Human, "beautify"); // v2 — активна
        var job = Job(UiPayload(card.Id, "Иначе", reroll: true, baseVersion: "v1.md"));

        var prompt = new V2KanbanBeautifyJobType(_service)
            .BuildPrompt(job, 0, job.Steps[0], "", new BackgroundJobTypeOptions());

        Assert.Contains("Версия один", prompt); // база реролла
        Assert.DoesNotContain("Версия два", prompt); // активная — не база
    }

    [Fact]
    public async Task UiCamelCasePayload_ApplyAsync_SavesBeautifyVersionActive()
    {
        var card = _service.Create("Оригинал", Actors.Human);
        var job = Job(UiPayload(card.Id, "Разверни", reroll: false, baseVersion: null));

        await new V2KanbanBeautifyJobType(_service)
            .ApplyAsync(job, "  Отредактированный текст  ", endpointId: "slot-1");

        var active = Assert.Single(_service.ListDescriptionVersions(card.Id), v => v.File == "v2.md");
        Assert.Equal("v2.md", _service.Find(card.Id)!.ActiveDescription);
        Assert.Equal("Отредактированный текст", _service.ReadActiveDescription(card.Id));
        Assert.Equal("beautify", active.Source);
        Assert.Equal("slot-1", active.Author);
    }

    [Fact]
    public async Task UiCamelCasePayload_ApplyAsync_RerollSource()
    {
        var card = _service.Create("Оригинал", Actors.Human);
        var job = Job(UiPayload(card.Id, "Иначе", reroll: true, baseVersion: "v1.md"));

        await new V2KanbanBeautifyJobType(_service)
            .ApplyAsync(job, "Другой вариант", endpointId: "slot-2");

        var version = Assert.Single(_service.ListDescriptionVersions(card.Id), v => v.File == "v2.md");
        Assert.Equal("reroll", version.Source);
    }

    [Fact]
    public void MalformedPayload_FallsBackToEmpty_CardNotFound()
    {
        // Битый payload не роняет раннер JsonException'ом: Parse → пустой payload
        // → CardId 0 → «Карточка 0 не найдена» (джоба падает как ошибка, не как крах).
        var job = Job("{не json");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new V2KanbanBeautifyJobType(_service)
                .BuildPrompt(job, 0, job.Steps[0], "", new BackgroundJobTypeOptions()));
        Assert.Contains("Карточка 0", ex.Message);
    }

    // ── Формат producer'а + LatestForCard (статус-бейдж на карточке) ─────────

    [Fact]
    public void BeautifyPayload_SerializesToCamelCaseWireFormat()
    {
        // Producer-сторона контракта: DTO сериализуется ровно в тот camelCase,
        // который UI писал анонимкой до консолидации и который лежит в data/background/.
        var json = JsonSerializer.Serialize(new BeautifyPayload
        {
            CardId = 3,
            Instruction = "Разверни",
            Reroll = true,
            BaseVersion = "v2.md",
        }, DomainJson.Options);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(3, doc.RootElement.GetProperty("cardId").GetInt32());
        Assert.Equal("Разверни", doc.RootElement.GetProperty("instruction").GetString());
        Assert.True(doc.RootElement.GetProperty("reroll").GetBoolean());
        Assert.Equal("v2.md", doc.RootElement.GetProperty("baseVersion").GetString());
    }

    private BackgroundJobQueue Queue() =>
        new(new JsonBackgroundJobStore(new JsonFileStore(Path.Combine(_root, "bg"))));

    [Fact]
    public void LatestForCard_IgnoresOtherTypesAndCards_PicksNewest()
    {
        var queue = Queue();
        var old = queue.Enqueue(V2KanbanBeautifyJobType.TypeId, UiPayload(1, "i", false, null));
        queue.Enqueue("project-name", "{}"); // чужой тип
        var otherCard = queue.Enqueue(V2KanbanBeautifyJobType.TypeId, UiPayload(2, "i", false, null));
        var newest = queue.Enqueue(V2KanbanBeautifyJobType.TypeId, UiPayload(1, "i2", false, null));
        old.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        otherCard.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        Assert.Equal(newest.Id, V2KanbanBeautifyJobType.LatestForCard(queue.List(), 1)!.Id);
    }

    [Fact]
    public void LatestForCard_SkipsMalformedPayload()
    {
        var queue = Queue();
        queue.Enqueue(V2KanbanBeautifyJobType.TypeId, "{битый");
        var good = queue.Enqueue(V2KanbanBeautifyJobType.TypeId, UiPayload(7, "i", false, null));

        Assert.Equal(good.Id, V2KanbanBeautifyJobType.LatestForCard(queue.List(), 7)!.Id);
    }

    [Fact]
    public void LatestForCard_MissingCardId_MatchesOnlyCardZero()
    {
        // Старая логики страниц: payload без cardId считался подходящим под ЛЮБУЮ
        // карточку (TryGetProperty → false → без continue). Новая: CardId=0 —
        // джоба без cardId видна только нулевой карточке (баг-фикс).
        var queue = Queue();
        queue.Enqueue(V2KanbanBeautifyJobType.TypeId, "{}");

        Assert.Null(V2KanbanBeautifyJobType.LatestForCard(queue.List(), 1));
        Assert.NotNull(V2KanbanBeautifyJobType.LatestForCard(queue.List(), 0));
    }

    [Fact]
    public void LatestForCard_EmptyQueue_Null()
    {
        Assert.Null(V2KanbanBeautifyJobType.LatestForCard(Queue().List(), 1));
    }

    // ── TaskIdFor (для UI: «какая карточка») ────────────────────────────────

    [Fact]
    public void TaskIdFor_BeautifyJob_ReturnsCardId()
    {
        var queue = Queue();
        var job = queue.Enqueue(V2KanbanBeautifyJobType.TypeId, UiPayload(42, "i", false, null));

        Assert.Equal(42, V2KanbanBeautifyJobType.TaskIdFor(job));
    }

    [Fact]
    public void TaskIdFor_NonBeautifyJob_ReturnsNull()
    {
        var queue = Queue();
        var job = queue.Enqueue("project-name", "{}");

        Assert.Null(V2KanbanBeautifyJobType.TaskIdFor(job));
    }

    [Fact]
    public void TaskIdFor_MalformedPayload_ReturnsNull()
    {
        var queue = Queue();
        var job = queue.Enqueue(V2KanbanBeautifyJobType.TypeId, "{битый");

        Assert.Null(V2KanbanBeautifyJobType.TaskIdFor(job));
    }
}