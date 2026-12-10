using System.Net;
using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессии второй волны аудита (reports/code-audit-2026-12-10-wave2.md):
/// каждая проверка привязана к номеру находки.
/// </summary>
public class Wave2RegressionTests
{
    // ── P1-1: терминальная тулза в середине батча ─────────────────────────

    [Fact]
    public async Task TerminalTool_MidBatch_PadsRemainingCalls()
    {
        // Батч [report_done, echo]: терминальная тулза НЕ последняя.
        var llm = new BatchToolCallLlmClient(
            (TerminalTools.ReportDone, "{\"result\":\"готово\"}"),
            ("echo", "{}"));
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        var events = new List<AgentEvent>();
        await foreach (var agentEvent in new AgentLoop().RunAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = llm,
            ToolRegistry = registry,
            Context = new ToolContext { AgentId = AgentId.New() },
        }))
        {
            events.Add(agentEvent);
        }

        Assert.Contains(events, e => e is TerminalToolCalledEvent { Name: TerminalTools.ReportDone });

        // Разговор well-formed: на каждый tool_call — ровно один tool-ответ.
        var assistant = conversation.Single(m => m.Role == ChatRole.Assistant);
        Assert.Equal(2, assistant.ToolCalls.Count);
        var toolResponses = conversation.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolResponses.Count);
        foreach (var call in assistant.ToolCalls)
        {
            Assert.Contains(toolResponses, r => r.ToolCallId == call.Id);
        }
    }

    // ── P1-2: DirectorId после Kill ───────────────────────────────────────

    [Fact]
    public async Task Kill_Director_ResetsDirectorId_QuestionGoesToHuman()
    {
        var (supervisor, llm) = CreateSupervisor();
        var directorId = supervisor.Spawn("director", "Дир");
        var workerId = supervisor.Spawn("worker", "Воркер");

        Assert.True(await supervisor.Kill(directorId));
        Assert.Null(supervisor.DirectorId);

        // Воркер задаёт вопрос директору — директора нет: вопрос должен
        // уйти человеку (OnHumanAttention), а не потеряться молча.
        string? attention = null;
        supervisor.OnHumanAttention += question => attention = question;
        llm.EnqueueToolCall(TerminalTools.AskDirector, "{\"question\":\"Что делать с X?\"}");

        await supervisor.RunTurnAsync(workerId);

        Assert.Equal("Что делать с X?", attention);
    }

    [Fact]
    public async Task Kill_Director_ReelectsOldestDirectorProfileAgent()
    {
        var (supervisor, _) = CreateSupervisor();
        var first = supervisor.Spawn("director", "Дир-1");
        var second = supervisor.Spawn("director", "Дир-2");
        Assert.Equal(first, supervisor.DirectorId);

        Assert.True(await supervisor.Kill(first));

        Assert.Equal(second, supervisor.DirectorId);
    }

    // ── P2-4: 4xx не роняет здоровье endpoint'а ───────────────────────────

    [Theory]
    [InlineData(400, false)] // вина клиента — endpoint жив
    [InlineData(408, true)]  // таймаут запроса — отказ
    [InlineData(429, true)]  // rate-limit — отказ
    [InlineData(500, true)]  // сервер — отказ
    public async Task HttpStatus_ClassifiesEndpointHealth(int status, bool expectFailure)
    {
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "ep", BaseUrl = "http://x/v1", MaxParallel = 4 }],
            _ => new ThrowingLlmClient(new LlmHttpStatusException(status, $"HTTP {status}")));

        for (var i = 0; i < 3; i++)
        {
            var client = manager.Resolve(null);
            await Assert.ThrowsAsync<LlmHttpStatusException>(
                async () =>
                {
                    await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
                    {
                    }
                });
        }

        var state = manager.GetState("ep");
        Assert.Equal(
            expectFailure ? EndpointState.Down : EndpointState.Up,
            state);
    }

    // ── P2-5: retry с бэкоффом (connection-level) ─────────────────────────

    [Fact]
    public async Task RetryingClient_RetriesNetworkErrors_BeforeFirstChunk()
    {
        var inner = new FlakyLlmClient(failuresBeforeSuccess: 2);
        var client = new RetryingLlmClient(
            inner, maxAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(1));

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(3, inner.Attempts);
        Assert.Contains(chunks, c => c.Kind == LlmChunkKind.ContentDelta);
    }

    [Fact]
    public async Task RetryingClient_DoesNotRetryHttpStatus()
    {
        var inner = new FlakyLlmClient(
            failuresBeforeSuccess: 5,
            failure: new LlmHttpStatusException(500, "server error"));
        var client = new RetryingLlmClient(
            inner, maxAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(1));

        await Assert.ThrowsAsync<LlmHttpStatusException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });

        Assert.Equal(1, inner.Attempts);
    }

    [Fact]
    public async Task RetryingClient_DoesNotRetry_AfterFirstChunk()
    {
        // Стрим начался, потом упал — повторить нельзя (дубли контента).
        var inner = new FlakyLlmClient(failuresBeforeSuccess: 1, failAfterFirstChunk: true);
        var client = new RetryingLlmClient(
            inner, maxAttempts: 3, baseDelay: TimeSpan.FromMilliseconds(1));

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });

        Assert.Equal(1, inner.Attempts);
    }

    // ── P2-5: overflow-retry строго один ──────────────────────────────────

    [Fact]
    public async Task OverflowRetry_RetriesTurnOnce()
    {
        var llm = new OverflowThenTextLlmClient();
        var supervisor = CreateSupervisorWithoutStore(llm);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal("ок", outcome.FinalText);
        Assert.Equal(2, llm.Calls); // первый — overflow, второй — успех
    }

    [Fact]
    public async Task OverflowRetry_OnlyOnce_NoInfiniteLoop()
    {
        // Оба вызова — overflow: повтор ровно один, дальше ошибка наружу.
        var llm = new OverflowThenTextLlmClient(alwaysOverflow: true);
        var supervisor = CreateSupervisorWithoutStore(llm);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(2, llm.Calls);
    }

    // ── P2-6: таймаут ожидания слота ─────────────────────────────────────

    [Fact]
    public async Task SlotWait_TimesOut_WhenEndpointSaturated()
    {
        var blocker = new BlockingLlmClient();
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "ep", BaseUrl = "http://x/v1", MaxParallel = 1 }],
            _ => blocker,
            slotWaitTimeout: TimeSpan.FromMilliseconds(200));

        // Первый стрим занимает единственный слот и висит. StreamAsync —
        // ленивый итератор: перечисление запускаем в фоне отдельной задачей.
        var drain = Task.Run(async () =>
        {
            await foreach (var _ in manager.Resolve(null).StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });

        try
        {
            // Ожидания ограничены: если фоновый стрим не стартовал или таймаут
            // слота не сработал — тест падает, а не вешает прогон навсегда.
            await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<SlotWaitTimeoutException>(async () =>
            {
                await foreach (var _ in manager.Resolve(null).StreamAsync(new LlmRequest { Messages = [] }))
                {
                }
            });
        }
        finally
        {
            // Слот освобождается в любом случае — фоновая задача не утечёт.
            blocker.Release.TrySetResult();
        }

        await drain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ── P2-8: reject ревью с мёртвым исполнителем ─────────────────────────

    [Fact]
    public async Task Reject_DeadAssignee_NoThrow_EventRecorded()
    {
        var (review, kanban, events) = CreateReviewFixture();
        var card = kanban.Create("Задача");
        var deadAgent = AgentId.New();
        kanban.Assign(card.Id, deadAgent, "director");
        kanban.Move(card.Id, TaskStatus.Review, "director");

        // Исполнитель мёртв (не заспавнен): reject не должен бросать.
        var result = await review.ReviewAsync(card.Id, ReviewVerdict.Reject, "переделать", "human");

        Assert.True(result.Success);
        Assert.DoesNotContain("комментарии отправлены", result.Message);
        Assert.Contains(events.Read(), e => e.Type == "review.rejected_assignee_gone");
    }

    // ── P3-12: повторный ToolCallStart не затирает аргументы ──────────────

    [Fact]
    public async Task DuplicateToolCallStart_PreservesAccumulatedArguments()
    {
        var llm = new DuplicateStartLlmClient();
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());
        var conversation = new List<ChatMessage>();

        await foreach (var _ in new AgentLoop().RunAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = llm,
            ToolRegistry = registry,
            Context = new ToolContext { AgentId = AgentId.New() },
        }))
        {
        }

        var assistant = conversation.First(m => m.Role == ChatRole.Assistant);
        var call = Assert.Single(assistant.ToolCalls);
        Assert.Equal("{\"a\":1}", call.ArgumentsJson);
    }

    // ── P3-16: машина состояний канбана ───────────────────────────────────

    [Fact]
    public void Kanban_DoneIsTerminal_OnlyReachableFromReview()
    {
        var (service, _) = CreateKanban();
        var card = service.Create("Задача");

        // Backlog → Done: мимо ревью — нельзя.
        Assert.Throws<InvalidOperationException>(
            () => service.Move(card.Id, TaskStatus.Done, "human"));

        // Легальный путь: Backlog → Review → Done.
        service.Move(card.Id, TaskStatus.Review, "director");
        service.Move(card.Id, TaskStatus.Done, "director");

        // Done → Backlog: терминальное состояние — нельзя.
        Assert.Throws<InvalidOperationException>(
            () => service.Move(card.Id, TaskStatus.Backlog, "human"));
    }

    // ── P2-5/P2-6: детекция обрыва стрима ─────────────────────────────────

    [Fact]
    public async Task TruncatedStream_Throws_WithoutDoneOrFinishReason()
    {
        var handler = new SseHandler("data: {\"choices\":[{\"delta\":{\"content\":\"частично\"}}]}");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        await Assert.ThrowsAsync<LlmStreamTruncatedException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });
    }

    [Fact]
    public async Task StreamWithDone_NoTruncationError()
    {
        var handler = new SseHandler(
            "data: {\"choices\":[{\"delta\":{\"content\":\"ок\"}}]}\n" +
            "data: [DONE]");
        var client = new OpenAiLlmClient("http://x/v1", handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        Assert.Contains(chunks, c => c.Text == "ок");
    }

    // ── P3-20: снапшот включает вложенный config, исключает bin ───────────

    [Fact]
    public void Snapshot_IncludesNestedConfig_ExcludesBin()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_snap_" + Guid.NewGuid().ToString("N")[..8]);
        var src = Path.Combine(root, "src", "App");
        Directory.CreateDirectory(Path.Combine(src, "config", "profiles"));
        Directory.CreateDirectory(Path.Combine(src, "bin"));
        File.WriteAllText(Path.Combine(src, "config", "profiles", "worker.json"), "{}");
        File.WriteAllText(Path.Combine(src, "bin", "app.dll"), "x");
        File.WriteAllText(Path.Combine(src, "Program.cs"), "//");

        new SnapshotCopier().Snapshot(root, Path.Combine(root, "snapshot"));

        Assert.True(File.Exists(
            Path.Combine(root, "snapshot", "src", "App", "config", "profiles", "worker.json")));
        Assert.False(File.Exists(Path.Combine(root, "snapshot", "src", "App", "bin", "app.dll")));
        Assert.True(File.Exists(Path.Combine(root, "snapshot", "src", "App", "Program.cs")));
    }

    // ── Фикстуры и стабы ──────────────────────────────────────────────────

    private static (AgentSupervisor Supervisor, ScriptedLlmClient Llm) CreateSupervisor()
    {
        var llm = new ScriptedLlmClient();
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_w2_" + Guid.NewGuid().ToString("N")[..8]);
        var store = new JsonFileStore(root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm);
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
        supervisor.RegisterProfile(new AgentProfile { Id = "director", Name = "Director" });
        return (supervisor, llm);
    }

    private static AgentSupervisor CreateSupervisorWithoutStore(ILlmClient llm)
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_w2_" + Guid.NewGuid().ToString("N")[..8]);
        var events = new FileEventLog(new JsonFileStore(root));
        var kanban = new KanbanService(new JsonTaskBoard(new JsonFileStore(root)), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm);
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
        return supervisor;
    }

    private static (ReviewService Review, KanbanService Kanban, FileEventLog Events) CreateReviewFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_w2rev_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var git = new GitService();
        var workspace = new GitWorkspace(git, [], root);
        var store = new JsonFileStore(Path.Combine(root, "data"));
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots);
        var review = new ReviewService(kanban, workspace, git, supervisor, events);
        return (review, kanban, events);
    }

    private static (KanbanService Service, FileEventLog Events) CreateKanban()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_w2kb_" + Guid.NewGuid().ToString("N")[..8]);
        var store = new JsonFileStore(root);
        var events = new FileEventLog(store);
        return (new KanbanService(new JsonTaskBoard(store), events), events);
    }

    /// <summary>Батч tool-вызовов в одном ответе (для проверки терминала в середине).</summary>
    private sealed class BatchToolCallLlmClient : ILlmClient
    {
        private readonly (string Name, string Arguments)[] _calls;

        public BatchToolCallLlmClient(params (string Name, string Arguments)[] calls) => _calls = calls;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < _calls.Length; i++)
            {
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.ToolCallStart,
                    ToolCallIndex = i,
                    ToolCallId = $"call_{i}",
                    ToolCallName = _calls[i].Name,
                };
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.ToolCallArguments,
                    ToolCallIndex = i,
                    ArgumentsDelta = _calls[i].Arguments,
                };
            }

            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "tool_calls",
            };
            await Task.CompletedTask;
        }
    }

    /// <summary>Клиент, всегда падающий заданным исключением.</summary>
    private sealed class ThrowingLlmClient(Exception exception) : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Throw(exception);
            yield break; // фактически недостижимо: Throw всегда бросает
        }

        private static void Throw(Exception exception) => throw exception;
    }

    /// <summary>
    /// Клиент-«джиггер»: первые N вызовов падают, дальше — текст.
    /// failAfterFirstChunk: падение после первого выданного чанка.
    /// </summary>
    private sealed class FlakyLlmClient : ILlmClient
    {
        private readonly Exception _failure;
        private readonly bool _failAfterFirstChunk;

        public int Attempts { get; private set; }

        public FlakyLlmClient(
            int failuresBeforeSuccess,
            Exception? failure = null,
            bool failAfterFirstChunk = false)
        {
            _failure = failure ?? new HttpRequestException("network down");
            _failAfterFirstChunk = failAfterFirstChunk;
            FailuresBeforeSuccess = failuresBeforeSuccess;
        }

        private int FailuresBeforeSuccess { get; }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (!_failAfterFirstChunk && Attempts <= FailuresBeforeSuccess)
            {
                throw _failure;
            }

            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ContentDelta,
                Text = "ок",
            };

            if (_failAfterFirstChunk)
            {
                throw _failure;
            }

            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "stop",
            };
            await Task.CompletedTask;
        }
    }

    /// <summary>Первый вызов — 400 «context length», дальше — текст.</summary>
    private sealed class OverflowThenTextLlmClient : ILlmClient
    {
        private readonly bool _alwaysOverflow;

        public int Calls { get; private set; }

        public OverflowThenTextLlmClient(bool alwaysOverflow = false) => _alwaysOverflow = alwaysOverflow;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            if (_alwaysOverflow || Calls == 1)
            {
                throw new LlmHttpStatusException(
                    400,
                    "This model's maximum context length is 4096 tokens (context length exceeded)");
            }

            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "ок" };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "stop",
            };
            await Task.CompletedTask;
        }
    }

    /// <summary>Стрим, висящий до ручного освобождения (для проверки таймаута слота).</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task;
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "done" };
            await Task.CompletedTask;
        }
    }

    /// <summary>Дублирующий ToolCallStart в середине аргументов (P3-12).</summary>
    private sealed class DuplicateStartLlmClient : ILlmClient
    {
        private int _calls;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) > 1)
            {
                // Второй вызов цикла — обычный текст, чтобы цикл завершился.
                yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "готово" };
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.Final,
                    FinishReason = "stop",
                };
                await Task.CompletedTask;
                yield break;
            }

            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallStart,
                ToolCallIndex = 0,
                ToolCallId = "c1",
                ToolCallName = "echo",
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallArguments,
                ToolCallIndex = 0,
                ArgumentsDelta = "{\"a\":",
            };
            // Сервер продублировал id/name того же вызова — аргументы не теряем.
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallStart,
                ToolCallIndex = 0,
                ToolCallId = "c1",
                ToolCallName = "echo",
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallArguments,
                ToolCallIndex = 0,
                ArgumentsDelta = "1}",
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "tool_calls",
            };
            await Task.CompletedTask;
        }
    }

    private sealed class EchoTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "echo",
            Description = "Эхо аргументов",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult($"echo: {argumentsJson}");
    }

    private sealed class SseHandler(string sse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
    }
}