using System.Text.Json;
using Shoggoth.Core.Background;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// End-to-end приёмка на стороне карточки (KANBAN_V2.md §5, BACKGROUND_QUEUE.md §7):
/// намерение бьютифая → джоба → раннер → applier пишет версию и гасит намерение →
/// recovery не дублирует погашенное намерение и ре-энqueue'ит незакрытое. Реальная
/// очередь + раннер + канбан с подставной моделью (без UI — логика жизненного цикла).
/// </summary>
public class BeautifyEndToEndTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_beautify_e2e_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly V2KanbanService _kanban;
    private readonly BackgroundJobQueue _queue;
    private readonly BackgroundJobRunner _runner;
    private readonly ScriptedLlmClient _llm;

    public BeautifyEndToEndTests()
    {
        _kanban = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
        _queue = new BackgroundJobQueue();
        _llm = new ScriptedLlmClient();
        var types = new BackgroundJobTypeRegistry();
        types.Register(new V2KanbanBeautifyJobType(_kanban));
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm,
            failureThreshold: 100); // ретраи не должны ронять endpoint в Down
        _runner = new BackgroundJobRunner(
            _queue, types,
            new BackgroundJobOptions { Concurrency = 1, RetryCooldownSeconds = 0 },
            slots, new FileEventLog(new JsonFileStore(Path.Combine(_root, "events"))));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }

    /// <summary>Как UI: намерение на карточку + джоба в очередь.</summary>
    private BackgroundJob EnqueueBeautify(int cardId, string instruction = "Разверни")
    {
        _kanban.RequestBeautify(cardId, new BeautifyRequest(instruction));
        return _queue.Enqueue(
            V2KanbanBeautifyJobType.TypeId,
            JsonSerializer.Serialize(
                new BeautifyPayload { CardId = cardId, Instruction = instruction }, DomainJson.Options),
            [new BackgroundJobStep { Instruction = instruction }]);
    }

    [Fact]
    public async Task FullCycle_JobDone_VersionWritten_IntentCleared()
    {
        var card = _kanban.Create("Короткая идея", Actors.Human);
        _llm.EnqueueText("Развёрнутая красивая идея");
        var job = EnqueueBeautify(card.Id);

        await RunUntilTerminalAsync(job.Id);

        Assert.Equal(BackgroundJobStatus.Done, _queue.Get(job.Id)!.Status);
        Assert.Equal("Развёрнутая красивая идея", _kanban.ReadActiveDescription(card.Id));
        Assert.Empty(_kanban.ListBeautifyRequested()); // приёмка: намерение погашено
    }

    [Fact]
    public async Task Recovery_AfterSuccess_IntentCleared_NothingToReEnqueue()
    {
        var card = _kanban.Create("Короткая идея", Actors.Human);
        _llm.EnqueueText("Развёрнутая идея");
        var job = EnqueueBeautify(card.Id);
        await RunUntilTerminalAsync(job.Id);

        // «Рестарт»: очередь рантайм (пуста), намерение погашено приёмкой → recovery
        // не находит что ре-энqueue'ить (дубля нет).
        Assert.Empty(_kanban.ListBeautifyRequested());
    }

    [Fact]
    public async Task Recovery_AfterLoss_IntentPending_ReEnqueueAndComplete()
    {
        var card = _kanban.Create("Короткая идея", Actors.Human);
        // Намерение поставлено, но джоба «потеряна» (краш до исполнения — очередь
        // рантайм, при рестарте пуста). Намерение переживает рестарт (карточка персист).
        _kanban.RequestBeautify(card.Id, new BeautifyRequest("Разверни"));
        Assert.Single(_kanban.ListBeautifyRequested());

        // Recovery-шаг (Program.cs) ре-энqueue'ит из ListBeautifyRequested.
        _llm.EnqueueText("Развёрнутая идея");
        var requeued = _queue.Enqueue(
            V2KanbanBeautifyJobType.TypeId,
            JsonSerializer.Serialize(
                new BeautifyPayload { CardId = card.Id, Instruction = "Разверни" }, DomainJson.Options),
            [new BackgroundJobStep { Instruction = "Разверни" }]);
        await RunUntilTerminalAsync(requeued.Id);

        Assert.Equal(BackgroundJobStatus.Done, _queue.Get(requeued.Id)!.Status);
        Assert.Equal("Развёрнутая идея", _kanban.ReadActiveDescription(card.Id));
        Assert.Empty(_kanban.ListBeautifyRequested()); // приёмка погасила намерение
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
                var job = _queue.Get(jobId);
                if (job is { Status: BackgroundJobStatus.Done or BackgroundJobStatus.Failed })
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
}
