using System.Runtime.CompilerServices;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// P1: учёт токенов (Final-чанки → outcome + накопление на сессии)
/// и отмена хода (CancelTurn → outcome.Canceled).
/// </summary>
public class TokenAndCancelTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-tc-{Guid.NewGuid():N}");
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public TokenAndCancelTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _kanban = new KanbanService(new JsonTaskBoard(_store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public async Task Turn_AccumulatesTokens()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        _llm.EnqueueTextWithUsage(new LlmUsage(100, 20), "ок");

        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.Equal(100, outcome.PromptTokens);
        Assert.Equal(20, outcome.CompletionTokens);

        var session = _supervisor.GetSession(id);
        Assert.Equal(100, session.PromptTokens);
        Assert.Equal(20, session.CompletionTokens);
    }

    [Fact]
    public async Task Turn_MultipleIterations_SumsTokens()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        // Итерация 1: тулз-вызов (usage 0/0 по умолчанию); итерация 2: текст с usage.
        _llm.EnqueueToolCall("unknown_tool", "{}");
        _llm.EnqueueTextWithUsage(new LlmUsage(60, 15), "готово");

        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.Equal(2, outcome.Iterations);
        Assert.Equal(60, outcome.PromptTokens);
        Assert.Equal(15, outcome.CompletionTokens);
    }

    [Fact]
    public async Task CancelTurn_StopsRunningTurn()
    {
        var blocking = new BlockingLlmClient();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "block", BaseUrl = "http://block/v1" }],
            _ => blocking);
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });

        var id = supervisor.Spawn("worker", "W-1");
        var turn = supervisor.RunTurnAsync(id);

        // Дождаться, пока ход реально стартовал.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (supervisor.GetSession(id).Agent.State != AgentState.Running
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(supervisor.CancelTurn(id));

        var outcome = await turn;
        Assert.True(outcome.Canceled);
        Assert.Null(outcome.Error);
        Assert.Equal(AgentState.Idle, supervisor.GetSession(id).Agent.State);
    }

    [Fact]
    public void CancelTurn_NoRunningTurn_ReturnsFalse()
    {
        var id = _supervisor.Spawn("worker", "W-1");
        Assert.False(_supervisor.CancelTurn(id));
    }

    /// <summary>LLM, который висит до отмены — для детерминированного теста отмены.</summary>
    private sealed class BlockingLlmClient : ILlmClient
    {
        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}