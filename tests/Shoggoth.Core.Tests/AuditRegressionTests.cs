using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессионные тесты по итогам аудита 2026-12-10
/// (reports/code-audit-2026-12-10.md): P1-гонки супервайзера, well-formedness
/// разговора при прерванных батчах тулз, граница компакции, пробуждение
/// ожидающих при росте ёмкости шлюза, single-probe half-open, разбор
/// мульти-дельт tool_calls.
/// </summary>
public class AuditRegressionTests
{
    // ── P1-3/P1-4: супервайзер ────────────────────────────────────────────

    [Fact]
    public async Task Kill_DuringTurn_DoesNotResurrectAgent()
    {
        var gated = new GatedLlmClient();
        var fixture = new SupervisorFixture(gated);
        var id = fixture.Supervisor.Spawn("worker", "W-1");

        var turn = fixture.Supervisor.RunTurnAsync(id);
        await gated.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await fixture.Supervisor.Kill(id));
        gated.Release();
        var outcome = await turn;

        Assert.True(outcome.Canceled);
        // Ход завершён после убийства: состояние на диске должно остаться Dead,
        // иначе после рестарта агент «восстанет».
        var record = fixture.AgentStore.LoadState(id.Value);
        Assert.NotNull(record);
        Assert.Equal(AgentState.Dead, record!.State);
    }

    [Fact]
    public async Task ConcurrentRunTurn_SecondCallerGetsBusy()
    {
        var gated = new GatedLlmClient();
        var fixture = new SupervisorFixture(gated);
        var id = fixture.Supervisor.Spawn("worker", "W-1");

        var first = fixture.Supervisor.RunTurnAsync(id);
        await gated.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        var second = await fixture.Supervisor.RunTurnAsync(id);
        Assert.True(second.Busy);

        gated.Release();
        var outcome = await first;
        Assert.False(outcome.Busy);
    }

    [Fact]
    public async Task CleanTextQuestion_PersistsToDirectorInbox()
    {
        // DIRECTOR_PROTOCOL волна 1: вопрос = чистовой текст, маршрутизируется
        // спавнеру (директору) и переживает рестарт (лежит в сторе).
        var script = new ScriptedLlmClient();
        var fixture = new SupervisorFixture(script);
        var directorId = fixture.Supervisor.Spawn("director", "Dir");
        var workerId = fixture.Supervisor.Spawn("worker", "W-1", spawnedBy: directorId);
        script.EnqueueText("Что делать с X?");

        await fixture.Supervisor.RunTurnAsync(workerId);

        // Сообщение должно выжить рестарт: лежит в сторе, а не только в памяти.
        // К концу отчёта прилипает статус подчинённых — сверяем начало (сам вопрос).
        var persisted = fixture.AgentStore.LoadInbox(directorId.Value);
        Assert.Contains(persisted,
            m => m.Text.StartsWith("Что делать с X?", StringComparison.Ordinal));
    }

    // ── P1-6: well-formedness разговора при прерванном батче тулз ─────────

    [Fact]
    public async Task ToolCallLimit_EveryCallGetsResponse()
    {
        var conversation = new List<ChatMessage>();
        var registry = new InMemoryToolRegistry();
        registry.Register(new EchoTool());

        var events = await CollectAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = new TwoCallLlmClient(),
            ToolRegistry = registry,
            MaxToolCalls = 1, // второй вызов упрётся в лимит
            Context = NewContext(),
        });

        Assert.Contains(events, e => e is AgentErrorEvent);

        // Каждый tool_call обязан получить ответ — иначе сервер отклонит
        // следующий запрос (400: tool_call без tool-ответа).
        var assistant = Assert.Single(conversation, m => m.Role == ChatRole.Assistant);
        Assert.Equal(2, assistant.ToolCalls.Count);
        var responses = conversation.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, responses.Count);
        foreach (var call in assistant.ToolCalls)
        {
            Assert.Contains(responses, r => r.ToolCallId == call.Id);
        }

        Assert.Contains(responses, r => r.Content.Contains("лимит"));
    }

    [Fact]
    public async Task Cancellation_DuringToolExecution_PadsRemainingCalls()
    {
        var conversation = new List<ChatMessage>();
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new InMemoryToolRegistry();
        registry.Register(new BlockingTool(started));

        var loopTask = Task.Run(async () =>
        {
            await foreach (var _ in new AgentLoop().RunAsync(new AgentLoopRequest
            {
                Conversation = conversation,
                Llm = new TwoCallLlmClient("block"),
                ToolRegistry = registry,
                Context = NewContext(),
            }, cts.Token))
            {
            }
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loopTask);

        // Ход отменён — но разговор остаётся well-formed: оба вызова с ответами.
        var assistant = Assert.Single(conversation, m => m.Role == ChatRole.Assistant);
        var responses = conversation.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(assistant.ToolCalls.Count, responses.Count);
        foreach (var call in assistant.ToolCalls)
        {
            Assert.Contains(responses, r => r.ToolCallId == call.Id);
        }
    }

    // ── P1-5: граница компакции не режет группу tool_calls ────────────────

    [Fact]
    public void FindBoundary_DoesNotSplitToolCallGroup()
    {
        var conversation = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.System, Content = "sys" },
            new() { Id = 2, Role = ChatRole.User, Content = "u1" },
            new()
            {
                Id = 3,
                Role = ChatRole.Assistant,
                ToolCalls = [new ToolCall { Id = "c1", Name = "t", ArgumentsJson = "{}" }],
            },
            new() { Id = 4, Role = ChatRole.Tool, ToolCallId = "c1", Content = "r1" },
            new() { Id = 5, Role = ChatRole.User, Content = "u2" },
            new()
            {
                Id = 6,
                Role = ChatRole.Assistant,
                ToolCalls = [new ToolCall { Id = "c2", Name = "t", ArgumentsJson = "{}" }],
            },
            new() { Id = 7, Role = ChatRole.Tool, ToolCallId = "c2", Content = "r2" },
            new() { Id = 8, Role = ChatRole.User, Content = "u3" },
        };

        // Объёмная граница (budget=4) набрала бы хвост до tool-ответа c2 — хвост
        // начинался бы с tool-сообщения без вызова. Аудит P1-5: откатываемся к
        // assistant-вызову c2, цепочка уходит в хвост целиком.
        var options = new CompactionOptions { MinMessagesToCompact = 2, KeepRatio = 0.3 };
        var boundary = ContextCompactor.FindBoundary(conversation, options);

        Assert.Equal(5, boundary);
        Assert.NotEqual(ChatRole.Tool, conversation[boundary].Role);
    }

    // ── P2-9: рост ёмкости шлюза будит ожидающих ──────────────────────────

    [Fact]
    public async Task PriorityGate_CapacityIncrease_WakesWaiters()
    {
        var gate = new PriorityGate(1);
        await gate.AcquireAsync(0);

        var waiting = gate.AcquireAsync(0);
        Assert.Equal(1, gate.WaitCount);

        gate.Capacity = 2; // без Release — ожидающий должен проснуться сам

        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, gate.Active);
        Assert.Equal(0, gate.WaitCount);

        gate.Release();
        gate.Release();
    }

    // ── P2-11: half-open — одна проба за раз ──────────────────────────────

    [Fact]
    public void SlotManager_HalfOpen_AllowsSingleProbe()
    {
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "only", BaseUrl = "http://only/v1" }],
            _ => new ScriptedLlmClient(),
            downCooldown: TimeSpan.Zero,
            failureThreshold: 1);
        manager.ReportFailure("only");
        Assert.Equal(EndpointState.Down, manager.GetState("only"));

        // Первая проба разрешена…
        Assert.Equal("only", manager.ResolveEndpoint(null).Id);

        // …вторая — нет: пока проба активна, endpoint не выдаётся повторно
        // (иначе волна запросов положит ещё живой сервер).
        Assert.Throws<InvalidOperationException>(() => manager.ResolveEndpoint(null));
    }

    // ── P3-17: все tool-вызовы дельты, не только первый ───────────────────

    [Fact]
    public async Task LlmClient_MultipleToolCallsInOneDelta_AllParsed()
    {
        var sse = "data: {\"choices\":[{\"delta\":{\"tool_calls\":["
                  + "{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"alpha\",\"arguments\":\"{}\"}},"
                  + "{\"index\":1,\"id\":\"c2\",\"function\":{\"name\":\"beta\",\"arguments\":\"{}\"}}"
                  + "]}}]}\n"
                  + "data: [DONE]";
        var handler = new SseHandler(sse);
        var client = new OpenAiLlmClient("http://x/v1", handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            chunks.Add(chunk);
        }

        Assert.Contains(chunks, c =>
            c.Kind == LlmChunkKind.ToolCallStart && c.ToolCallName == "alpha");
        Assert.Contains(chunks, c =>
            c.Kind == LlmChunkKind.ToolCallStart && c.ToolCallName == "beta");
    }

    // ── P2-14: git-аргументы с '-' отклоняются ────────────────────────────

    [Fact]
    public async Task GitService_DashPrefixedTarget_Rejected()
    {
        var git = new GitService();
        var result = await git.DiffAsync(Path.GetTempPath(), "-foo");
        Assert.False(result.Success);
        Assert.Contains("начинаться с '-'", result.Error);
    }

    // ── Фикстуры и стабы ──────────────────────────────────────────────────

    private sealed class SupervisorFixture : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), "shoggoth_audit_fx_" + Guid.NewGuid().ToString("N")[..8]);

        public JsonFileStore Store { get; }
        public FileAgentStore AgentStore { get; }
        public AgentSupervisor Supervisor { get; }

        public SupervisorFixture(ILlmClient slotLlm)
        {
            Directory.CreateDirectory(_root);
            Store = new JsonFileStore(_root);
            AgentStore = new FileAgentStore(Store);
            var events = new FileEventLog(Store);
            var kanban = new KanbanService(new JsonTaskBoard(Store), events);

            var slots = new SlotManager(
                [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
                _ => slotLlm);
            Supervisor = new AgentSupervisor(
                new InMemoryToolRegistry(), events, kanban, slots, AgentStore);
            Supervisor.RegisterProfile(new AgentProfile
            {
                Id = "worker",
                Name = "Worker",
                SystemPrompt = "Ты — исполнитель.",
            });
            Supervisor.RegisterProfile(new AgentProfile
            {
                Id = "director",
                Name = "Director",
                SystemPrompt = "Ты — директор.",
            });
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); }
            catch { /* уборка фикстуры — не критична */ }
        }
    }

    /// <summary>Стрим, который держится до явного Release (гонки/отмена).</summary>
    private sealed class GatedLlmClient : ILlmClient
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
        }
    }

    /// <summary>Один стрим — два tool-вызова (c1, c2) с РАЗНЫМИ аргументами
    /// (иначе LoopGuard склеит их как дубликаты) под именем _toolName.</summary>
    private sealed class TwoCallLlmClient : ILlmClient
    {
        private readonly string _toolName;

        public TwoCallLlmClient(string toolName = "echo") => _toolName = toolName;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallStart,
                ToolCallIndex = 0,
                ToolCallId = "c1",
                ToolCallName = _toolName,
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallArguments,
                ToolCallIndex = 0,
                ArgumentsDelta = """{"n":1}""",
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallStart,
                ToolCallIndex = 1,
                ToolCallId = "c2",
                ToolCallName = _toolName,
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallArguments,
                ToolCallIndex = 1,
                ArgumentsDelta = """{"n":2}""",
            };
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = "tool_calls",
            };
        }
    }

    private sealed class EchoTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "echo",
            Description = "Эхо",
            ParametersJsonSchema = "{}",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult("echo");
    }

    private sealed class BlockingTool : ITool
    {
        private readonly TaskCompletionSource _started;

        public BlockingTool(TaskCompletionSource started) => _started = started;

        public ToolDefinition Definition { get; } = new()
        {
            Name = "block",
            Description = "Блокируется до отмены",
            ParametersJsonSchema = "{}",
        };

        public async Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return "never";
        }
    }

    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly string _sse;

        public SseHandler(string sse) => _sse = sse;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_sse, System.Text.Encoding.UTF8, "text/event-stream"),
            });
    }

    private static ToolContext NewContext() => new() { AgentId = AgentId.New() };

    private static async Task<List<AgentEvent>> CollectAsync(AgentLoopRequest request)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in new AgentLoop().RunAsync(request))
        {
            events.Add(agentEvent);
        }

        return events;
    }
}