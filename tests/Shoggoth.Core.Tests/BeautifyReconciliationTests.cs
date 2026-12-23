using System.Text.Json;
using Shoggoth.Core.Background;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Авто-сверка результата бьютифая (BACKGROUND_JOBS.md; идея PR #107, адаптированная
/// на V2): якорь — версия описания с <see cref="DescriptionVersion.JobId"/> джобы.
/// <see cref="V2KanbanBeautifyJobType.TryConfirmStoredResult"/> + сверка раннером
/// Unknown-джоб при старте и после ошибки применения (без повторной генерации).
/// </summary>
public class BeautifyReconciliationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_recon_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly V2KanbanService _kanban;
    private readonly BackgroundJobQueue _queue;
    private readonly BackgroundJobTypeRegistry _types;
    private readonly V2KanbanBeautifyJobType _beautify;
    private readonly ScriptedLlmClient _llm;
    private readonly FileEventLog _events;
    private readonly BackgroundJobRunner _runner;

    public BeautifyReconciliationTests()
    {
        _kanban = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
        _queue = new BackgroundJobQueue(new JsonBackgroundJobStore(new JsonFileStore(Path.Combine(_root, "bg"))));
        _types = new BackgroundJobTypeRegistry();
        _beautify = new V2KanbanBeautifyJobType(_kanban);
        _types.Register(_beautify);
        _events = new FileEventLog(new JsonFileStore(Path.Combine(_root, "events")));
        _llm = new ScriptedLlmClient();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm,
            failureThreshold: 100);
        _runner = new BackgroundJobRunner(
            _queue, _types, new BackgroundJobOptions { Concurrency = 1, RetryCooldownSeconds = 0 },
            slots, _events);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort уборка
        }
    }

    private BackgroundJob EnqueueBeautify(int cardId, string instruction = "разверни") =>
        _queue.Enqueue(
            V2KanbanBeautifyJobType.TypeId,
            JsonSerializer.Serialize(new BeautifyPayload { CardId = cardId, Instruction = instruction }),
            [new BackgroundJobStep { Instruction = instruction }]);

    // ── TryConfirmStoredResult ──────────────────────────────────────────────

    [Fact]
    public async Task TryConfirm_AfterApply_ReturnsTrue()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var job = EnqueueBeautify(card.Id);
        await _beautify.ApplyAsync(job, "Отредактированный текст", "slot-1");

        Assert.True(_beautify.TryConfirmStoredResult(job));
    }

    [Fact]
    public void TryConfirm_WithoutVersion_ReturnsFalse()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var job = EnqueueBeautify(card.Id);

        Assert.False(_beautify.TryConfirmStoredResult(job));
    }

    [Fact]
    public async Task TryConfirm_JobIdMismatch_ReturnsFalse()
    {
        // Якорь — jobId: версия другой джобы той же карточки НЕ подтверждает эту.
        var card = _kanban.Create("Идея", Actors.Human);
        var job1 = EnqueueBeautify(card.Id);
        var job2 = EnqueueBeautify(card.Id);
        await _beautify.ApplyAsync(job1, "Текст", "slot-1");

        Assert.True(_beautify.TryConfirmStoredResult(job1));
        Assert.False(_beautify.TryConfirmStoredResult(job2));
    }

    [Fact]
    public async Task TryConfirm_HiddenVersion_Counts_StaysHidden()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var job = EnqueueBeautify(card.Id);
        await _beautify.ApplyAsync(job, "Текст", "slot-1");
        _kanban.HideDescriptionVersion(card.Id, "v2.md", true, "human");

        Assert.True(_beautify.TryConfirmStoredResult(job)); // результат сохранён (потом скрыт)
        Assert.True(_kanban.ListDescriptionVersions(card.Id).Single(v => v.File == "v2.md").Hidden); // не воскрешена
    }

    [Fact]
    public void TryConfirm_MissingCard_ReturnsNull()
    {
        var job = EnqueueBeautify(999); // карточки нет

        Assert.Null(_beautify.TryConfirmStoredResult(job));
    }

    [Fact]
    public void TryConfirm_MalformedPayload_ReturnsNull()
    {
        var job = new BackgroundJob
        {
            Id = "bg-1",
            Type = V2KanbanBeautifyJobType.TypeId,
            PayloadJson = "{битый",
        };

        Assert.Null(_beautify.TryConfirmStoredResult(job));
    }

    // ── Модель данных ───────────────────────────────────────────────────────

    [Fact]
    public void AddDescriptionVersion_WithJobId_RoundTripsThroughStore()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var version = _kanban.AddDescriptionVersion(card.Id, "Текст", Actors.Background, "beautify", jobId: "bg-0007");
        Assert.Equal("bg-0007", version.JobId);

        // Чтение с диска (JSON round-trip): JobId сохраняется и восстанавливается.
        var reloaded = _kanban.ListDescriptionVersions(card.Id).Single(v => v.File == version.File);
        Assert.Equal("bg-0007", reloaded.JobId);
    }

    [Fact]
    public async Task BeautifyApply_WritesJobId()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var job = EnqueueBeautify(card.Id);
        await _beautify.ApplyAsync(job, "Текст", "slot-1");

        var version = _kanban.ListDescriptionVersions(card.Id).Single(v => v.File == "v2.md");
        Assert.Equal(job.Id, version.JobId);
    }

    // ── Сверка раннером ─────────────────────────────────────────────────────

    [Fact]
    public async Task Reconcile_UnknownWithStoredResult_MarksDoneOnStartup()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var job = EnqueueBeautify(card.Id);
        await _beautify.ApplyAsync(job, "Текст", "slot-1"); // версия с job.Id
        _queue.MarkUnknown(job.Id); // краш: исход отправки неизвестен
        Assert.Equal(BackgroundJobStatus.Unknown, _queue.Get(job.Id)!.Status);

        await RunBrieflyAsync();

        Assert.Equal(BackgroundJobStatus.Done, _queue.Get(job.Id)!.Status);
        Assert.Contains(_events.Read(),
            e => e.Type == DomainEventTypes.JobDone && e.PayloadJson.Contains(job.Id));
    }

    [Fact]
    public async Task Reconcile_UnknownWithoutResult_StaysUnknown()
    {
        var card = _kanban.Create("Идея", Actors.Human);
        var job = EnqueueBeautify(card.Id);
        _queue.MarkUnknown(job.Id); // версия не записана — сверять нечем

        await RunBrieflyAsync();

        Assert.Equal(BackgroundJobStatus.Unknown, _queue.Get(job.Id)!.Status);
    }

    [Fact]
    public async Task ApplyError_AfterResultWrite_MarksDone_NotRetried()
    {
        var type = new WriteThenThrowJobType();
        _types.Register(type);
        _llm.EnqueueText("результат");
        var job = _queue.Enqueue(type.Id, "{}", [new BackgroundJobStep()]);

        await RunUntilTerminalAsync(job.Id);

        Assert.Equal(BackgroundJobStatus.Done, _queue.Get(job.Id)!.Status);
        Assert.Equal(1, type.ApplyCalls); // не ретраил — результат уже сохранён
    }

    /// <summary>Короткий прогон раннера (сверка при старте) с последующей отменой.</summary>
    private async Task RunBrieflyAsync()
    {
        using var cts = new CancellationTokenSource();
        var run = _runner.RunAsync(cts.Token);
        try
        {
            await Task.Delay(300, cts.Token);
        }
        finally
        {
            cts.Cancel();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
                // штатный shutdown цикла
            }
        }
    }

    private async Task RunUntilTerminalAsync(string jobId)
    {
        using var cts = new CancellationTokenSource();
        var run = _runner.RunAsync(cts.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (_queue.Get(jobId) is { Status: BackgroundJobStatus.Done or BackgroundJobStatus.Failed })
                {
                    return;
                }

                await Task.Delay(50, cts.Token);
            }

            throw new TimeoutException($"Джоба {jobId} не достигла терминального состояния");
        }
        finally
        {
            cts.Cancel();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
                // штатный shutdown цикла
            }
        }
    }

    /// <summary>Тип, пишущий «результат» и падающий после: проверяет сверку после ошибки применения.</summary>
    private sealed class WriteThenThrowJobType : IBackgroundJobType
    {
        public string Id => "write-throw";

        public string DisplayName => "Тест";

        public bool ResultWritten { get; private set; }

        public int ApplyCalls { get; private set; }

        public string BuildPrompt(
            BackgroundJob job,
            int stepIndex,
            BackgroundJobStep step,
            string previousOutput,
            BackgroundJobTypeOptions options) => "prompt";

        public Task ApplyAsync(
            BackgroundJob job,
            string output,
            string? endpointId = null,
            CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            ResultWritten = true; // «версия записана»
            throw new InvalidOperationException("сбой после записи");
        }

        public bool? TryConfirmStoredResult(BackgroundJob job) => ResultWritten;
    }
}