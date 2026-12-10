using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессии третьей волны аудита (reports/code-audit-2026-12-10-wave3.md):
/// каждая проверка привязана к номеру находки (W3-*).
/// </summary>
public class Wave3RegressionTests
{
    // ── H-1: ToolPolicy применяется при исполнении, а не только при рекламировании ──

    [Fact]
    public async Task DeniedTool_NotExecuted_PolicyEnforcedAtExecution()
    {
        var llm = new ScriptedLlmClient();
        llm.EnqueueToolCall("echo", "{}"); // echo запрещён профилем
        llm.EnqueueText("готово");         // финальный ответ после tool-вызова

        var executed = false;
        var registry = new InMemoryToolRegistry();
        registry.Register(new TrackingTool("echo", () => executed = true));

        var conversation = new List<ChatMessage>();
        var profile = new AgentProfile { Id = "worker", Name = "Worker", DeniedTools = ["echo"] };

        await foreach (var _ in new AgentLoop().RunAsync(new AgentLoopRequest
        {
            Conversation = conversation,
            Llm = llm,
            ToolRegistry = registry,
            Profile = profile,
            Context = new ToolContext { AgentId = AgentId.New() },
        }))
        {
        }

        // Тулз НЕ исполнен (политика сработала до ExecuteAsync)...
        Assert.False(executed);

        // ...и разговор well-formed: tool-ответ с ошибкой на вызов.
        var toolMessage = Assert.Single(conversation, m => m.Role == ChatRole.Tool);
        Assert.Contains("не разрешена", toolMessage.Content);
    }

    [Fact]
    public async Task AllowedTool_Executed_WhenPolicyPermits()
    {
        var llm = new ScriptedLlmClient();
        llm.EnqueueToolCall("echo", "{}");
        llm.EnqueueText("готово"); // финальный ответ после tool-вызова

        var executed = false;
        var registry = new InMemoryToolRegistry();
        registry.Register(new TrackingTool("echo", () => executed = true));

        var profile = new AgentProfile { Id = "worker", Name = "Worker" }; // пусто = все тулзы

        await foreach (var _ in new AgentLoop().RunAsync(new AgentLoopRequest
        {
            Conversation = [],
            Llm = llm,
            ToolRegistry = registry,
            Profile = profile,
            Context = new ToolContext { AgentId = AgentId.New() },
        }))
        {
        }

        Assert.True(executed);
    }

    // ── W3-14: report_done на уже Done-задаче не роняет ход ─────────────────────

    [Fact]
    public async Task ReportDone_OnDoneTask_DoesNotFailTurn()
    {
        var (supervisor, kanban, llm) = CreateSupervisorWithBoard();
        var card = kanban.Create("Задача");

        // Легальный путь в Done: Review → Done (задачу закрыли, пока агент работал).
        kanban.Move(card.Id, TaskStatus.Review, "director");
        kanban.Move(card.Id, TaskStatus.Done, "director");

        var id = supervisor.Spawn("worker", "Воркер", taskId: card.Id);
        llm.EnqueueToolCall(TerminalTools.ReportDone, "{\"result\":\"готово\"}");

        var outcome = await supervisor.RunTurnAsync(id);

        // Раньше Move(Done → Review) бросал → ход падал с LastError. Теперь — тихо.
        Assert.Null(outcome.Error);
        Assert.Equal(TerminalTools.ReportDone, outcome.TerminalTool);
        // Задача осталась Done (недопустимый переход не выполнен).
        Assert.Equal(TaskStatus.Done, kanban.Find(card.Id)!.Status);
    }

    // ── W3-5: SpawnOrder персистится → счётчик спавна продолжается после рестарта ──

    [Fact]
    public void RestoreSessions_ContinuesSpawnOrder()
    {
        var root = TempRoot();
        var jsonStore = new JsonFileStore(root);
        var agentStore = new FileAgentStore(jsonStore);

        AgentSupervisor Create()
        {
            var events = new FileEventLog(jsonStore);
            var kanban = new KanbanService(new JsonTaskBoard(jsonStore), events);
            var slots = new SlotManager(
                [new ServerEndpoint { Id = "t", BaseUrl = "http://t/v1" }], _ => new ScriptedLlmClient());
            var supervisor = new AgentSupervisor(
                new InMemoryToolRegistry(), events, kanban, slots, agentStore);
            supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
            return supervisor;
        }

        var s1 = Create();
        s1.Spawn("worker", "W1"); // порядок 1
        s1.Spawn("worker", "W2"); // порядок 2

        // «Рестарт»: новый супервайзер restores из того же стора.
        var s2 = Create();
        s2.RestoreSessions();

        var w3 = s2.Spawn("worker", "W3");
        var record = agentStore.LoadState(w3.Value);

        // До фикса SpawnOrder не персистился → _spawnCounter сбрасывался в 0 →
        // W3 получал порядок 1 (коллизия с W1). Теперь — продолжает с 2 → порядок 3.
        Assert.Equal(3, record!.SpawnOrder);
    }

    // ── W3-8: дубли Id endpoint'ов не роняют SlotManager на старте ───────────────

    [Fact]
    public void SlotManager_DuplicateEndpointIds_Deduplicated()
    {
        var manager = new SlotManager(
            [
                new ServerEndpoint { Id = "dup", BaseUrl = "http://a/v1" },
                new ServerEndpoint { Id = "dup", BaseUrl = "http://b/v1" },
            ],
            _ => new MarkerLlmClient());

        // Раньше ToDictionary бросал ArgumentException → краш хоста на старте.
        Assert.Single(manager.Endpoints);
        Assert.Equal("http://a/v1", manager.Endpoints[0].BaseUrl); // первое вхождение
    }

    // ── W3-13: снапшот исключает вложенный data/ внутри src/, но берёт config/ ────

    [Fact]
    public void Snapshot_ExcludesNestedDataInSrc_KeepsConfig()
    {
        var root = TempRoot();
        var src = Path.Combine(root, "src", "App");
        Directory.CreateDirectory(Path.Combine(src, "data", "agents"));
        Directory.CreateDirectory(Path.Combine(src, "config"));
        File.WriteAllText(Path.Combine(src, "data", "agents", "x.json"), "{}");
        File.WriteAllText(Path.Combine(src, "config", "p.json"), "{}");
        File.WriteAllText(Path.Combine(src, "Program.cs"), "//");

        new SnapshotCopier().Snapshot(root, Path.Combine(root, "snap"));

        var snap = Path.Combine(root, "snap", "src", "App");
        Assert.False(File.Exists(Path.Combine(snap, "data", "agents", "x.json"))); // W3-13
        Assert.True(File.Exists(Path.Combine(snap, "config", "p.json")));          // P3-20
        Assert.True(File.Exists(Path.Combine(snap, "Program.cs")));
    }

    // ── W3-2: исключение из DisposeAsync не пропускает Release слота ─────────────

    [Fact]
    public async Task DisposeAsyncThrows_SlotReleased_AndExceptionSwallowed()
    {
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "ep", BaseUrl = "http://x/v1", MaxParallel = 2 }],
            _ => new ThrowingDisposeLlmClient());

        var client = manager.Resolve(null);

        // Раньше: DisposeAsync бросал → Release пропускался (слот тек вечно) и
        // исключение пролетало в потребителя. Теперь: слот освобождён, бросок поглощён.
        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        Assert.Equal(0, manager.GetGate("ep")!.Active);
    }

    // ── W3-3: потребитель бросил стрим — ложный ReportFailure не начисляется ──────

    [Fact]
    public async Task ConsumerAbandonsStream_NoFalseFailure()
    {
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "ep", BaseUrl = "http://x/v1" }],
            _ => new ChunkyLlmClient(),
            failureThreshold: 1);

        var client = manager.Resolve(null);
        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            break; // потребитель бросает стрим посреди генерации
        }

        // Раньше: completed=false + токен не отменён → ReportFailure → Down при
        // живом сервере. Теперь: consumer-side исключение нейтрально для здоровья.
        Assert.Equal(EndpointState.Up, manager.GetState("ep"));
    }

    // ── Фикстуры и стабы ────────────────────────────────────────────────────────

    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), "shoggoth_w3_" + Guid.NewGuid().ToString("N")[..8]);

    private static (AgentSupervisor Supervisor, KanbanService Kanban, ScriptedLlmClient Llm)
        CreateSupervisorWithBoard()
    {
        var root = TempRoot();
        var jsonStore = new JsonFileStore(root);
        var llm = new ScriptedLlmClient();
        var events = new FileEventLog(jsonStore);
        var kanban = new KanbanService(new JsonTaskBoard(jsonStore), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }], _ => llm);
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots, new FileAgentStore(jsonStore));
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
        return (supervisor, kanban, llm);
    }

    private sealed class TrackingTool(string name, Action onExecute) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = name,
            Description = "тестовый тулз",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
        {
            onExecute();
            return Task.FromResult("ok");
        }
    }

    private sealed class MarkerLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>Стрим с несколькими чанками (для теста consumer-side abandon).</summary>
    private sealed class ChunkyLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "a" };
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "b" };
            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
            await Task.CompletedTask;
        }
    }

    /// <summary>
    /// Клиент, у которого DisposeAsync enumerator'а бросает (W3-2). Реализован
    /// через явный IAsyncEnumerator (не async-iterator), чтобы контролировать
    /// DisposeAsync.
    /// </summary>
    private sealed class ThrowingDisposeLlmClient : ILlmClient
    {
        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request, CancellationToken cancellationToken = default)
            => new ThrowingDisposeEnumerable();

        private sealed class ThrowingDisposeEnumerable : IAsyncEnumerable<LlmChunk>
        {
            public IAsyncEnumerator<LlmChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default)
                => new ThrowingDisposeEnumerator();
        }

        private sealed class ThrowingDisposeEnumerator : IAsyncEnumerator<LlmChunk>
        {
            private int _yielded;

            public LlmChunk Current { get; } = new()
            {
                Kind = LlmChunkKind.ContentDelta,
                Text = "ok",
            };

            public ValueTask<bool> MoveNextAsync()
            {
                if (_yielded == 0)
                {
                    _yielded = 1;
                    return ValueTask.FromResult(true);
                }

                return ValueTask.FromResult(false);
            }

            public ValueTask DisposeAsync() => throw new InvalidOperationException("dispose boom");
        }
    }
}
