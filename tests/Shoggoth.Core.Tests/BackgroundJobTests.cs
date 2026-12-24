using Shoggoth.Core.Background;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Фоновые джобы (BACKGROUND_QUEUE.md §7): очередь (рантайм, без персиста) + раннер
/// (цепочка шагов, ретраи с кулдауном, кап попыток, «нет endpoint'а» ≠ попытка),
/// резолв endpoint'а из разрешённого списка. Краш-безопасность (Unknown/маркеры/
/// CompletedSteps) снята вместе с персистом бэклога — приёмка на стороне приёмщика.
/// </summary>
public class BackgroundJobTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_bg_" + Guid.NewGuid().ToString("N")[..8]);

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

    // ── Очередь ────────────────────────────────────────────────────────────

    [Fact]
    public void Queue_EnqueueDequeue_Completes()
    {
        var queue = new BackgroundJobQueue();

        var job = queue.Enqueue("test", "{}");
        Assert.Equal(BackgroundJobStatus.Queued, job.Status);

        var dequeued = queue.TryDequeue();
        Assert.NotNull(dequeued);
        Assert.Equal(job.Id, dequeued!.Id);
        Assert.Equal(BackgroundJobStatus.Running, dequeued.Status);

        queue.Complete(job.Id);
        Assert.Equal(BackgroundJobStatus.Done, queue.Get(job.Id)!.Status);
    }

    [Fact]
    public void Queue_Cooldown_JobNotDequeuedUntilExpired()
    {
        var queue = new BackgroundJobQueue();
        var job = queue.Enqueue("test", "{}");

        // Кулдаун в будущем — джобу не берут.
        queue.Requeue(job.Id, countAttempt: false, TimeSpan.FromMinutes(5), null);
        Assert.Null(queue.TryDequeue());

        // Кулдаун в прошлом — берут.
        queue.Requeue(job.Id, countAttempt: false, TimeSpan.FromMinutes(-5), null);
        Assert.NotNull(queue.TryDequeue());
    }

    [Fact]
    public void Requeue_GoesQueued_CountsAttempt()
    {
        // Ретрай после отказа: ре-энqueue с учётом попытки (кулдаун — на усмотрение
        // раннера). Гарда «частичный прогресс → Unknown» больше нет (бэклог рантаймовый).
        var queue = new BackgroundJobQueue();
        var job = queue.Enqueue("test", "{}");
        queue.TryDequeue();

        queue.Requeue(job.Id, countAttempt: true, TimeSpan.Zero, "сбой");

        var requeued = queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Queued, requeued.Status);
        Assert.Equal(1, requeued.Attempts);
    }

    [Fact]
    public void Queue_RetryNote_SetOnRequeueAndFail_ResetOnManualRetry()
    {
        // Прозрачность решения ретрая: заметка живёт на джобе (видимость в UI),
        // ручной ретрай её сбрасывает.
        var queue = new BackgroundJobQueue();
        var job = queue.Enqueue("test", "{}");

        queue.TryDequeue();
        queue.Requeue(job.Id, countAttempt: true, TimeSpan.Zero, "сбой", note: "повтор — обрыв связи");
        Assert.Equal("повтор — обрыв связи", queue.Get(job.Id)!.RetryNote);

        queue.TryDequeue();
        queue.Fail(job.Id, "сбой", 2, note: "не ретраим — подтверждённый отказ");
        Assert.Equal("не ретраим — подтверждённый отказ", queue.Get(job.Id)!.RetryNote);

        queue.Retry(job.Id);
        Assert.Null(queue.Get(job.Id)!.RetryNote);
    }

    // ── Раннер ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Runner_SingleStep_CompletesAndApplies()
    {
        var llm = new ScriptedLlmClient();
        llm.EnqueueText("отредактированный текст");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 3;
            options.RetryCooldownSeconds = 0;
        });
        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "бьютифай" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(BackgroundJobStatus.Done, runner.Queue.Get(job.Id)!.Status);
        Assert.Equal("отредактированный текст", type.AppliedOutput);
        Assert.Single(type.Prompts);
        Assert.Contains("бьютифай", type.Prompts[0]);
    }

    [Fact]
    public async Task Runner_MultiStep_ChainsOutputBetweenSteps()
    {
        var llm = new ScriptedLlmClient();
        llm.EnqueueText("шаг1");
        llm.EnqueueText("шаг2");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.RetryCooldownSeconds = 0;
        });

        var job = runner.Enqueue("test", "{}",
        [
            new BackgroundJobStep { Instruction = "instr0" },
            new BackgroundJobStep { Instruction = "instr1" },
        ]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(BackgroundJobStatus.Done, runner.Queue.Get(job.Id)!.Status);
        Assert.Equal(2, type.Prompts.Count);
        Assert.Contains("prev=", type.Prompts[0]);
        Assert.Contains("prev=шаг1", type.Prompts[1]); // выход шага 1 → вход шага 2
        Assert.Equal("шаг2", type.AppliedOutput);
    }

    [Fact]
    public async Task Runner_LlmFailure_ThenSuccess_Completes()
    {
        // Первый вызов падает, второй успешен: джоба ре-энqueueится и доходит до Done.
        var llm = new FlakyLlmClient(failuresBeforeSuccess: 1, successText: "успех");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 5;
            options.RetryCooldownSeconds = 0;
        });

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        Assert.Equal(BackgroundJobStatus.Done, runner.Queue.Get(job.Id)!.Status);
        Assert.Equal("успех", type.AppliedOutput);
        Assert.Equal(1, runner.Queue.Get(job.Id)!.Attempts); // одна неудача засчитана
    }

    [Fact]
    public async Task Runner_PersistentFailure_HitsAttemptCap_MarksFailed()
    {
        var llm = new FlakyLlmClient(failuresBeforeSuccess: int.MaxValue, successText: "не придёт");
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 2;
            options.RetryCooldownSeconds = 0;
        });

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        await RunUntilTerminalAsync(runner, job.Id, cts.Token);

        var final = runner.Queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Failed, final.Status);
        Assert.Equal(2, final.Attempts);
        Assert.Null(type.AppliedOutput); // applier не вызывался
    }

    [Fact]
    public async Task Runner_NoAvailableEndpoint_RequeuesWithoutCountingAttempt()
    {
        // Разрешённый endpoint лежит → джоба ждёт, попытка НЕ тратится (иначе
        // временный даун сервера сжёг бы все попытки джобы).
        var llm = new ScriptedLlmClient();
        var type = new RecordingJobType();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "only", BaseUrl = "http://only/v1" }],
            _ => llm,
            failureThreshold: 1);
        slots.ReportFailure("only"); // → Down
        Assert.Equal(EndpointState.Down, slots.GetState("only"));

        var options = new BackgroundJobOptions { MaxAttempts = 5, RetryCooldownSeconds = 3 };
        options.GetOrAddType("test").AllowedEndpoints = ["only"];
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(type);
        var queue = new BackgroundJobQueue();
        var runner = new BackgroundJobRunner(queue, registry, options, slots, new FileEventLog(Store()));

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);

        // Даём раннеру один цикл: джоба должна вернуться в Queued без роста attempts.
        await Task.Delay(600);
        var current = queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Queued, current.Status);
        Assert.Equal(0, current.Attempts);
    }

    [Fact]
    public async Task Runner_GatewayEngineFailure_NotRetried()
    {
        // #118: 429 local_engine_failed на шлюзе (без Retry-After) — задание уже
        // принято (назначено движку), повтор означал бы вторую генерацию. Джоба
        // падает сразу, LLM вызван один раз (без ретрая).
        var llm = new ThrowingLlmClient(new LlmHttpStatusException(429, "local_engine_failed"));
        var type = new RecordingJobType();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "gw", BaseUrl = "http://gw/v1", GatewayManaged = true }],
            _ => llm,
            failureThreshold: 100);
        var options = new BackgroundJobOptions { Concurrency = 1, MaxAttempts = 5, RetryCooldownSeconds = 0 };
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(type);
        var queue = new BackgroundJobQueue();
        var runner = new BackgroundJobRunner(queue, registry, options, slots, new FileEventLog(Store()));

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        await RunUntilTerminalAsync(runner, job.Id, CancellationToken.None);

        var final = queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Failed, final.Status);
        Assert.Equal(1, llm.Calls); // один POST — без ретрая
        Assert.Null(type.AppliedOutput);
        // Прозрачность: юзер видит, ПОЧЕМУ не ретранули (подтверждённый отказ).
        Assert.Contains("не ретраим", final.RetryNote);
    }

    [Fact]
    public async Task Runner_Shutdown_CancelsRunningJob()
    {
        // #117: shutdown — идущая джоба отменяется (Cancelled), а не ре-энqueue'ится:
        // POST мог уже уйти, и перезапуск отправил бы его повторно.
        var llm = new BlockingLlmClient();
        var type = new RecordingJobType();
        var (runner, cts) = CreateRunner(llm, type, options =>
        {
            options.MaxAttempts = 5;
            options.RetryCooldownSeconds = 0;
        });
        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);

        var run = runner.RunAsync(cts.Token);
        await llm.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)); // джоба Running, LLM-вызов идёт
        cts.Cancel(); // shutdown

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
               runner.Queue.Get(job.Id)!.Status != BackgroundJobStatus.Cancelled)
        {
            await Task.Delay(50);
        }

        try { await run; } catch (OperationCanceledException) { }

        Assert.Equal(BackgroundJobStatus.Cancelled, runner.Queue.Get(job.Id)!.Status);
    }

    [Fact]
    public async Task Runner_RetryableFailure_ExhaustsCap_RequeueEventAndNote()
    {
        // #109: обрыв связи ретраибель, но после капа попыток джоба падает. На первом
        // отказе — ре-энqueue (событие job.requeued + заметка «повтор»), на последнем —
        // «исчерпан кап». Прозрачность: решение ретрая видно в журнале и заметке.
        var llm = new ThrowingLlmClient(new HttpRequestException("обрыв"));
        var type = new RecordingJobType();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm,
            failureThreshold: 100);
        var options = new BackgroundJobOptions { Concurrency = 1, MaxAttempts = 2, RetryCooldownSeconds = 0 };
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(type);
        var queue = new BackgroundJobQueue();
        var events = new FileEventLog(Store());
        var runner = new BackgroundJobRunner(queue, registry, options, slots, events);

        var job = runner.Enqueue("test", "{}", [new BackgroundJobStep { Instruction = "i" }]);
        await RunUntilTerminalAsync(runner, job.Id, CancellationToken.None);

        var final = queue.Get(job.Id)!;
        Assert.Equal(BackgroundJobStatus.Failed, final.Status);
        Assert.Equal(2, final.Attempts);
        Assert.Equal(2, llm.Calls); // две попытки, затем кап
        Assert.Contains("исчерпан кап", final.RetryNote);

        // Первый отказ дал ровно один ре-энqueue с деталью «попытка N/M ... причина».
        // Payload события хранит кириллицу в \u-эскейпах — парсим JSON, а не ищем подстроку.
        var requeued = events.Read().Where(e => e.Type == DomainEventTypes.JobRequeued).ToList();
        Assert.Single(requeued);
        using var doc = System.Text.Json.JsonDocument.Parse(requeued[0].PayloadJson);
        var detail = doc.RootElement.GetProperty("detail").GetString();
        Assert.Contains("попытка 1/2", detail);
        Assert.Contains("обрыв связи", detail);
    }

    // ── Резолв endpoint'а из разрешённого списка ───────────────────────────

    [Fact]
    public void ResolveFromAllowed_ListOrderBeatsAutoOrder()
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1" },
                new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1" },
            ],
            _ => new ScriptedLlmClient());

        // «low» стоит в списке первым, хотя в авто-порядке (свободные слоты, затем
        // Id) он идёт после «high». Порядок в списке важнее авто-порядка.
        var resolved = slots.TryResolveFromAllowed(["low", "high"], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("low", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_EmptyList_UsesAutoOrder()
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1" },
                new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1" },
            ],
            _ => new ScriptedLlmClient());

        // Пустой список = авто: оба со свободными слотами — первый по Id.
        var resolved = slots.TryResolveFromAllowed([], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("high", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_ExcludesDownEndpoints()
    {
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" },
                new ServerEndpoint { Id = "b", BaseUrl = "http://b/v1" },
            ],
            _ => new ScriptedLlmClient(),
            failureThreshold: 1);
        slots.ReportFailure("a"); // лучший лежит

        var resolved = slots.TryResolveFromAllowed(["a", "b"], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("b", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_EmptyList_AnyAvailable()
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "x", BaseUrl = "http://x/v1" }],
            _ => new ScriptedLlmClient());

        var resolved = slots.TryResolveFromAllowed([], slotPriority: -10);
        Assert.NotNull(resolved);
        Assert.Equal("x", resolved!.Value.Endpoint.Id);
    }

    [Fact]
    public void ResolveFromAllowed_AllDown_ReturnsNull()
    {
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "x", BaseUrl = "http://x/v1" }],
            _ => new ScriptedLlmClient(),
            failureThreshold: 1);
        slots.ReportFailure("x");

        Assert.Null(slots.TryResolveFromAllowed(["x"], slotPriority: -10));
    }

    // ── Хелперы ────────────────────────────────────────────────────────────

    private (BackgroundJobRunner Runner, CancellationTokenSource Cts) CreateRunner(
        ILlmClient llm,
        RecordingJobType type,
        Action<BackgroundJobOptions> configure)
    {
        var options = new BackgroundJobOptions { Concurrency = 1 };
        configure(options);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm,
            failureThreshold: 100); // ретраи не должны ронять endpoint в Down
        var registry = new BackgroundJobTypeRegistry();
        registry.Register(type);
        var queue = new BackgroundJobQueue();
        var runner = new BackgroundJobRunner(
            queue, registry, options, slots, new FileEventLog(Store()));
        return (runner, new CancellationTokenSource());
    }

    private static async Task RunUntilTerminalAsync(
        BackgroundJobRunner runner,
        string jobId,
        CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var run = runner.RunAsync(linked.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var job = runner.Queue.Get(jobId);
                if (job is { Status: BackgroundJobStatus.Done or BackgroundJobStatus.Failed })
                {
                    return;
                }

                await Task.Delay(50, linked.Token);
            }

            throw new TimeoutException($"Джоба {jobId} не достигла терминального состояния");
        }
        finally
        {
            linked.Cancel();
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

    private sealed class RecordingJobType : IBackgroundJobType
    {
        public string Id => "test";

        public string DisplayName => "Тест";

        public List<string> Prompts { get; } = [];

        public string? AppliedOutput { get; private set; }

        public string BuildPrompt(
            BackgroundJob job,
            int stepIndex,
            BackgroundJobStep step,
            string previousOutput,
            BackgroundJobTypeOptions options)
        {
            Prompts.Add($"[{stepIndex}] {step.Instruction} prev={previousOutput}");
            return $"prompt-{stepIndex}";
        }

        public Task ApplyAsync(
            BackgroundJob job,
            string output,
            string? endpointId = null,
            CancellationToken cancellationToken = default)
        {
            AppliedOutput = output;
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyLlmClient : ILlmClient
    {
        private readonly int _failuresBeforeSuccess;
        private readonly string _successText;
        private int _calls;

        public FlakyLlmClient(int failuresBeforeSuccess, string successText)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
            _successText = successText;
        }

        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            _calls++;
            if (_calls <= _failuresBeforeSuccess)
            {
                // #109: обрыв связи — ретраибельный сбой, очередь повторит.
                throw new HttpRequestException("временный сбой");
            }

            return TextAsync();

            async IAsyncEnumerable<LlmChunk> TextAsync()
            {
                await Task.CompletedTask;
                yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = _successText };
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.Final,
                    Usage = new LlmUsage(0, 0),
                    FinishReason = "stop",
                };
            }
        }
    }

    /// <summary>Всегда бросает заданное исключение; считает вызовы (для проверки «один POST»).</summary>
    private sealed class ThrowingLlmClient : ILlmClient
    {
        private readonly Exception _exception;

        public int Calls { get; private set; }

        public ThrowingLlmClient(Exception exception) => _exception = exception;

        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw _exception;
        }
    }

    /// <summary>Блокируется до отмены токена (сигнал <see cref="Started"/> при входе).</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return WaitAsync(cancellationToken);
        }

        private static async IAsyncEnumerable<LlmChunk> WaitAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token); // OperationCanceledException при отмене
            yield break;
        }
    }
}
