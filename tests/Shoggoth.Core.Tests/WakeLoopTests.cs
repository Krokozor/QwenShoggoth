using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Wake-цикл: Send будит агента, RunWakeLoopAsync крутит ходы до простоя.
/// </summary>
public class WakeLoopTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_wake_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;

    public WakeLoopTests()
    {
        var store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(store);
        _events = new FileEventLog(store);
        _kanban = new KanbanService(new JsonTaskBoard(store), _events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(_tools, _events, _kanban, slots, _agentStore);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
    }

    [Fact]
    public async Task Send_WakesAgent_TurnRuns()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueText("Ответил");

        using var cts = new CancellationTokenSource();
        var loopTask = _supervisor.RunWakeLoopAsync(cts.Token);

        _supervisor.Send(id, "Вопрос");

        // Ждём, пока ход отработает (появится assistant-ответ).
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var conversation = _supervisor.GetSession(id).Conversation;
            if (conversation.Any(m => m.Role == ChatRole.Assistant && m.Content.Contains("Ответил")))
            {
                break;
            }

            await Task.Delay(20);
        }

        cts.Cancel();
        try
        {
            await loopTask;
        }
        catch (OperationCanceledException)
        {
            // штатное завершение цикла
        }

        var session = _supervisor.GetSession(id);
        Assert.Contains(session.Conversation,
            m => m.Role == ChatRole.User && m.Content.Contains("Вопрос"));
        Assert.Contains(session.Conversation,
            m => m.Role == ChatRole.Assistant && m.Content.Contains("Ответил"));
        Assert.Empty(session.Inbox);
    }

    [Fact]
    public async Task RunUntilIdle_DoesNothingWithEmptyInbox()
    {
        var id = _supervisor.Spawn("worker", "Worker-1");

        await _supervisor.RunUntilIdleAsync(id);

        // без сообщений в inbox ход не крутится — скриптованных ответов нет,
        // если бы ход стартовал, ScriptedLlmClient бросил бы исключение
        var conversation = _supervisor.GetSession(id).Conversation;
        Assert.DoesNotContain(conversation, m => m.Role == ChatRole.Assistant);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}