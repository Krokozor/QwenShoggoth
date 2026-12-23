using Shoggoth.Core.Background;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Фасад <see cref="BackgroundJobs"/> — единая точка входа в подсистему фоновых
/// джоб (BACKGROUND_JOBS.md): постановка с валидацией типа, отмена/ретрай/пауза,
/// события job.cancelled / job.queued.
/// </summary>
public class BackgroundJobsFacadeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_bgfacade_" + Guid.NewGuid().ToString("N")[..8]);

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

    private JsonFileStore Store() => new(_root);

    private (BackgroundJobs Jobs, BackgroundJobQueue Queue, ScriptedLlmClient Llm) Create(
        Action<BackgroundJobOptions>? configure = null)
    {
        var options = new BackgroundJobOptions { Concurrency = 1, RetryCooldownSeconds = 0 };
        configure?.Invoke(options);
        var llm = new ScriptedLlmClient();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm,
            failureThreshold: 100);
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(new NoopJobType());
        var queue = new BackgroundJobQueue(new JsonBackgroundJobStore(Store()));
        var events = new FileEventLog(Store());
        var runner = new BackgroundJobRunner(queue, registry, options, slots, events);
        return (new BackgroundJobs(queue, runner, registry, events), queue, llm);
    }

    // ── Enqueue ─────────────────────────────────────────────────────────────

    [Fact]
    public void Enqueue_UnknownType_Throws()
    {
        var (jobs, _, _) = Create();

        var ex = Assert.Throws<ArgumentException>(() => jobs.Enqueue("no-such-type", "{}"));
        Assert.Contains("no-such-type", ex.Message);
    }

    [Fact]
    public void Enqueue_KnownType_JobQueued_AndEvent()
    {
        var (jobs, queue, _) = Create();

        var job = jobs.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);

        Assert.Equal(BackgroundJobStatus.Queued, queue.Get(job.Id)!.Status);
        Assert.Single(jobs.List());
        Assert.Contains(new FileEventLog(Store()).Read(),
            e => e.Type == DomainEventTypes.JobQueued && e.PayloadJson.Contains(job.Id));
    }

    // ── Cancel ──────────────────────────────────────────────────────────────

    [Fact]
    public void Cancel_Queued_MarksCancelled_AndEvent()
    {
        var (jobs, queue, _) = Create();
        var job = jobs.Enqueue("test", "{}");

        Assert.True(jobs.Cancel(job.Id));

        Assert.Equal(BackgroundJobStatus.Cancelled, queue.Get(job.Id)!.Status);
        Assert.Contains(new FileEventLog(Store()).Read(),
            e => e.Type == DomainEventTypes.JobCancelled && e.PayloadJson.Contains(job.Id));
    }

    [Fact]
    public void Cancel_RunningJob_ReturnsFalse_StaysRunning()
    {
        var (jobs, queue, _) = Create();
        var job = jobs.Enqueue("test", "{}");
        queue.TryDequeue(); // → Running

        Assert.False(jobs.Cancel(job.Id));
        Assert.Equal(BackgroundJobStatus.Running, queue.Get(job.Id)!.Status);
    }

    [Fact]
    public void Cancel_DoneJob_ReturnsFalse()
    {
        var (jobs, queue, _) = Create();
        var job = jobs.Enqueue("test", "{}");
        queue.Complete(job.Id);

        Assert.False(jobs.Cancel(job.Id));
        Assert.Equal(BackgroundJobStatus.Done, queue.Get(job.Id)!.Status);
    }

    [Fact]
    public void Cancel_MissingJob_ReturnsFalse()
    {
        var (jobs, _, _) = Create();

        Assert.False(jobs.Cancel("bg-9999"));
    }

    // ── Retry ───────────────────────────────────────────────────────────────

    [Fact]
    public void Retry_Failed_ResetsToQueued_AndEvent()
    {
        var (jobs, queue, _) = Create();
        var job = jobs.Enqueue("test", "{}");
        queue.Fail(job.Id, "сбой", 5);

        Assert.True(jobs.Retry(job.Id));

        var retried = queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Queued, retried.Status);
        Assert.Equal(0, retried.Attempts);
        Assert.Null(retried.LastError);
        Assert.Contains(new FileEventLog(Store()).Read(),
            e => e.Type == DomainEventTypes.JobQueued && e.PayloadJson.Contains(job.Id));
    }

    [Fact]
    public void Retry_QueuedJob_ReturnsFalse()
    {
        var (jobs, _, _) = Create();
        var job = jobs.Enqueue("test", "{}");

        Assert.False(jobs.Retry(job.Id));
    }

    // ── Pause / Resume ──────────────────────────────────────────────────────

    [Fact]
    public async Task Pause_StopsDequeue_Resume_Continues()
    {
        var (jobs, queue, llm) = Create();
        llm.EnqueueText("готово");
        var job = jobs.Enqueue("test", "{}");

        jobs.Pause();
        Assert.True(jobs.IsPaused);

        using var cts = new CancellationTokenSource();
        var run = jobs.RunAsync(cts.Token);
        try
        {
            await Task.Delay(400, cts.Token); // раннер крутится, но на паузе
            Assert.Equal(BackgroundJobStatus.Queued, queue.Get(job.Id)!.Status);

            jobs.Resume();
            Assert.False(jobs.IsPaused);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (queue.Get(job.Id)!.Status == BackgroundJobStatus.Done)
                {
                    break;
                }

                await Task.Delay(50, cts.Token);
            }

            Assert.Equal(BackgroundJobStatus.Done, queue.Get(job.Id)!.Status);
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

    // ── Чтение ──────────────────────────────────────────────────────────────

    [Fact]
    public void List_Get_Passthrough()
    {
        var (jobs, _, _) = Create();
        var job = jobs.Enqueue("test", "{}");

        Assert.Single(jobs.List());
        Assert.Equal(job.Id, jobs.Get(job.Id)!.Id);
        Assert.Null(jobs.Get("bg-9999"));
    }

    private sealed class NoopJobType : IBackgroundJobType
    {
        public string Id => "test";

        public string DisplayName => "Тест";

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
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}