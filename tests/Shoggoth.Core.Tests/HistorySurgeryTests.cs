using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Хирургия истории (QP-паттерны: правка / откат / реролл) и per-сессия
/// оверрайд усилия размышления (комбо у ввода).
/// </summary>
public class HistorySurgeryTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_surgery_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ScriptedLlmClient _llm = new();
    private readonly FileAgentStore _agentStore;
    private readonly AgentSupervisor _supervisor;

    public HistorySurgeryTests()
    {
        Directory.CreateDirectory(_root);
        var store = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(store);
        var events = new FileEventLog(store);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, slots, _agentStore);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
            Limits = { ReasoningEffort = "medium" },
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }

    private AgentId SpawnWorker() => _supervisor.Spawn("worker", "W");

    private static ChatMessage Msg(int id, ChatRole role, string content = "") =>
        new() { Id = id, Role = role, Content = content };

    // — Усилие размышления (комбо у ввода) —

    [Fact]
    public async Task Effort_OverrideWins_OverProfile_ThenRestored()
    {
        var id = SpawnWorker();
        _llm.EnqueueText("ok");
        await _supervisor.RunTurnAsync(id);
        Assert.Equal("medium", _llm.Requests[^1].ReasoningEffort); // профиль

        _supervisor.SetReasoningEffort(id, "low");
        _llm.EnqueueText("ok");
        await _supervisor.RunTurnAsync(id);
        Assert.Equal("low", _llm.Requests[^1].ReasoningEffort); // оверрайд

        _supervisor.SetReasoningEffort(id, null);
        _llm.EnqueueText("ok");
        await _supervisor.RunTurnAsync(id);
        Assert.Equal("medium", _llm.Requests[^1].ReasoningEffort); // снова профиль
    }

    [Fact]
    public void Effort_Override_PersistsToState()
    {
        var id = SpawnWorker();
        _supervisor.SetReasoningEffort(id, "high");
        Assert.Equal("high", _agentStore.LoadState(id.Value)?.ReasoningEffortOverride);
    }

    // — Правка сообщения —

    [Fact]
    public void EditMessage_UpdatesContentAndReasoning_PersistsHistory()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));
        session.Conversation.Add(new ChatMessage
        {
            Id = 3,
            Role = ChatRole.Assistant,
            Content = "старый ответ",
            Reasoning = "старые мысли",
        });
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        Assert.True(_supervisor.EditMessage(id, 3, "новый ответ", "новые мысли"));

        var edited = session.ConversationSnapshot().Single(m => m.Id == 3);
        Assert.Equal("новый ответ", edited.Content);
        Assert.Equal("новые мысли", edited.Reasoning);

        // Персист: перечитанная история содержит правку.
        var reloaded = _agentStore.LoadHistory(id.Value).Single(m => m.Id == 3);
        Assert.Equal("новый ответ", reloaded.Content);
        Assert.Equal("новые мысли", reloaded.Reasoning);
    }

    [Fact]
    public void EditMessage_EmptyReasoning_ClearsIt()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            Content = "x",
            Reasoning = "были мысли",
        });

        Assert.True(_supervisor.EditMessage(id, 2, "x", "   "));
        Assert.Null(session.ConversationSnapshot().Single(m => m.Id == 2).Reasoning);
    }

    [Fact]
    public void EditMessage_UnknownId_False()
    {
        var id = SpawnWorker();
        Assert.False(_supervisor.EditMessage(id, 999, "x", null));
        Assert.False(_supervisor.EditMessage(AgentId.New(), 1, "x", null));
    }

    // — Правка tool-вызовов (ручная чистка истории при зацикливании) —

    private static ChatMessage ToolMsg(int id, string callId, string content = "результат") =>
        new() { Id = id, Role = ChatRole.Tool, Content = content, ToolCallId = callId };

    [Fact]
    public void EditMessage_ToolCallArguments_Replaced_Persisted()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{\"command\":\"dir\"}" }],
        });
        session.Conversation.Add(ToolMsg(3, "c1"));
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        Assert.True(_supervisor.EditMessage(id, 2, "", null,
            [new ToolCallEdit(0, "{\"command\":\"dir /b\"}", false)]));

        var edited = session.ConversationSnapshot().Single(m => m.Id == 2);
        Assert.Equal("{\"command\":\"dir /b\"}", edited.ToolCalls.Single().ArgumentsJson);
        Assert.Equal("c1", edited.ToolCalls.Single().Id); // ID и имя не меняются
        Assert.NotNull(session.ConversationSnapshot().SingleOrDefault(m => m.Id == 3)); // результат на месте

        var reloaded = _agentStore.LoadHistory(id.Value).Single(m => m.Id == 2);
        Assert.Equal("{\"command\":\"dir /b\"}", reloaded.ToolCalls.Single().ArgumentsJson);
    }

    [Fact]
    public void EditMessage_ToolCallRemoved_ItsResultRemovedToo()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            ToolCalls =
            [
                new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{}" },
                new ToolCall { Id = "c2", Name = "read_file", ArgumentsJson = "{}" },
            ],
        });
        session.Conversation.Add(ToolMsg(3, "c1"));
        session.Conversation.Add(ToolMsg(4, "c2"));

        // Удаляем ВТОРОЙ вызов: висячий tool-результат сервер отклонил бы,
        // поэтому удаляется вызов + его результат вместе.
        Assert.True(_supervisor.EditMessage(id, 2, "", null,
            [new ToolCallEdit(1, null, true)]));

        var snap = session.ConversationSnapshot();
        Assert.Equal(["c1"], snap.Single(m => m.Id == 2).ToolCalls.Select(c => c.Id));
        Assert.Contains(snap, m => m.Id == 3); // первый результат на месте
        Assert.DoesNotContain(snap, m => m.Id == 4);

        var reloaded = _agentStore.LoadHistory(id.Value);
        Assert.DoesNotContain(reloaded, m => m.Id == 4);
        Assert.Single(reloaded.Single(m => m.Id == 2).ToolCalls);
    }

    [Fact]
    public void EditMessage_AllToolCallsRemoved_MessageBecomesTextOnly()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{}" }],
        });
        session.Conversation.Add(ToolMsg(3, "c1"));

        Assert.True(_supervisor.EditMessage(id, 2, "текст вместо вызова", null,
            [new ToolCallEdit(0, null, true)]));

        var snap = session.ConversationSnapshot();
        var edited = snap.Single(m => m.Id == 2);
        Assert.Empty(edited.ToolCalls);
        Assert.Equal("текст вместо вызова", edited.Content);
        Assert.DoesNotContain(snap, m => m.Id == 3);
    }

    [Fact]
    public void EditMessage_InvalidToolArgumentsJson_RejectedAtomically()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            Content = "старый",
            ToolCalls = [new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{\"a\":1}" }],
        });

        // Невалидный JSON — вся правка отклоняется, контент и вызов не меняются.
        Assert.False(_supervisor.EditMessage(id, 2, "новый", null,
            [new ToolCallEdit(0, "{сломанный", false)]));

        // Выход за границу списка — тоже отказ.
        Assert.False(_supervisor.EditMessage(id, 2, "новый", null,
            [new ToolCallEdit(5, "{}", false)]));

        var edited = session.ConversationSnapshot().Single(m => m.Id == 2);
        Assert.Equal("старый", edited.Content);
        Assert.Equal("{\"a\":1}", edited.ToolCalls.Single().ArgumentsJson);
    }

    [Fact]
    public void EditMessage_ToolCallEmptyArguments_NormalizedToBraces()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{\"a\":1}" }],
        });

        // Пустые аргументы — валидно, нормализуются в "{}" (сервер примет).
        Assert.True(_supervisor.EditMessage(id, 2, "", null, [new ToolCallEdit(0, "", false)]));
        Assert.Equal("{}", session.ConversationSnapshot().Single(m => m.Id == 2).ToolCalls.Single().ArgumentsJson);
    }

    [Fact]
    public void EditMessage_ToolEdits_BusyAgent_False()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(new ChatMessage
        {
            Id = 2,
            Role = ChatRole.Assistant,
            ToolCalls = [new ToolCall { Id = "c1", Name = "shell", ArgumentsJson = "{}" }],
        });

        // Ход идёт — мутация разговора параллельна циклу, правка отклоняется.
        Assert.True(session.TryBeginTurn());
        try
        {
            Assert.False(_supervisor.EditMessage(id, 2, "", null, [new ToolCallEdit(0, "{}", true)]));
        }
        finally
        {
            session.EndTurn();
        }
    }

    // — Откат (truncate) —

    [Fact]
    public void TruncateFrom_RemovesTail_PersistsHistory()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.AddRange(
        [
            Msg(2, ChatRole.User, "первый"),
            Msg(3, ChatRole.Assistant, "ответ"),
            Msg(4, ChatRole.User, "второй"),
            Msg(5, ChatRole.Assistant, "ответ2"),
        ]);
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        Assert.Equal(TruncateFailure.None, _supervisor.TruncateFrom(id, 4));

        var conversation = session.ConversationSnapshot();
        Assert.Equal([1, 2, 3], conversation.Select(m => m.Id)); // system(1) + хвост до 4
        Assert.Equal(3, _agentStore.LoadHistory(id.Value).Count);
    }

    [Fact]
    public void TruncateFrom_ToolMessage_RollsBackToOwnerGroup()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.AddRange(
        [
            Msg(2, ChatRole.User, "задача"),
            new ChatMessage
            {
                Id = 3,
                Role = ChatRole.Assistant,
                Content = "вызываю тулзу",
                ToolCalls = [new ToolCall { Id = "call_a", Name = "shell" }],
            },
            new ChatMessage { Id = 4, Role = ChatRole.Tool, Content = "результат", ToolCallId = "call_a" },
            Msg(5, ChatRole.Assistant, "итог"),
        ]);

        // Откат с tool-ответа: хвост не может начинаться с tool-сообщения —
        // удаляется вся группа (assistant с tool_calls + tool-ответ + итог).
        Assert.Equal(TruncateFailure.None, _supervisor.TruncateFrom(id, 4));
        Assert.Equal([1, 2], session.ConversationSnapshot().Select(m => m.Id));
    }

    [Fact]
    public void TruncateFrom_System_Rejected()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        Assert.Equal(TruncateFailure.SystemMessage, _supervisor.TruncateFrom(id, 1)); // system — основание разговора
        Assert.Equal(2, session.ConversationSnapshot().Count);
    }

    [Fact]
    public void TruncateFrom_MissingMessage_NotFound()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        // Сообщение уже удалено (например, повторным откатом) — честная причина.
        Assert.Equal(TruncateFailure.MessageNotFound, _supervisor.TruncateFrom(id, 99));
        Assert.Equal(2, session.ConversationSnapshot().Count);
    }

    [Fact]
    public void TruncateFrom_KeepsMessageIdCounter_NoReuse()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));
        session.Conversation.Add(Msg(3, ChatRole.Assistant, "ответ"));
        session.MessageIds.Next = 10; // как будто уже было 9 сообщений

        Assert.Equal(TruncateFailure.None, _supervisor.TruncateFrom(id, 3));

        // §16.16: ID не переиспользуются — откат не откатывает счётчик.
        Assert.Equal(10, session.MessageIds.Next);
    }

    // — Очистка контекста (тулза clear_agent_history) —

    [Fact]
    public void ClearHistory_KeepsSystemPrompt_PersistsHistory()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.AddRange(
        [
            Msg(2, ChatRole.User, "старая задача"),
            Msg(3, ChatRole.Assistant, "старый ответ"),
        ]);
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        var (ok, _) = _supervisor.ClearHistory(id);

        Assert.True(ok);
        Assert.Equal([1], session.ConversationSnapshot().Select(m => m.Id)); // system(1) — основание
        Assert.Single(_agentStore.LoadHistory(id.Value));
    }

    [Fact]
    public void ClearHistory_ClearsInbox_OldTasksDoNotLeak()
    {
        var id = SpawnWorker();
        _supervisor.Send(id, "старая задача", wake: false);
        _supervisor.Send(id, "и ещё одна", wake: false);

        var (ok, _) = _supervisor.ClearHistory(id);

        Assert.True(ok);
        Assert.Empty(_supervisor.GetSession(id).Inbox);
    }

    [Fact]
    public void ClearHistory_UnknownAgent_NotFound()
    {
        var (ok, message) = _supervisor.ClearHistory(AgentId.New());
        Assert.False(ok);
        Assert.Contains("не найден", message);
    }

    // — Оповещение UI об изменении истории (LiveHub.Changed → перерисовка) —

    [Fact]
    public void TruncateFrom_RaisesHistoryChanged()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        AgentId? raised = null;
        _supervisor.HistoryChanged += aid => raised = aid;

        Assert.Equal(TruncateFailure.None, _supervisor.TruncateFrom(id, 2));
        Assert.Equal(id, raised);
    }

    [Fact]
    public void TruncateFrom_Failure_DoesNotRaiseHistoryChanged()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        var raised = 0;
        _supervisor.HistoryChanged += _ => raised++;

        Assert.Equal(TruncateFailure.SystemMessage, _supervisor.TruncateFrom(id, 1));
        Assert.Equal(TruncateFailure.MessageNotFound, _supervisor.TruncateFrom(id, 99));
        Assert.Equal(0, raised);
    }

    // — Откат ДО сообщения (TruncateAfter: цель остаётся, хвост после неё удаляется) —

    [Fact]
    public void TruncateAfter_KeepsTarget_RemovesTail()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.AddRange(
        [
            Msg(2, ChatRole.User, "первый"),
            Msg(3, ChatRole.Assistant, "ответ"),
            Msg(4, ChatRole.User, "второй"),
            Msg(5, ChatRole.Assistant, "ответ2"),
        ]);
        _agentStore.SaveHistory(id.Value, session.ConversationSnapshot());

        Assert.Equal(TruncateFailure.None, _supervisor.TruncateAfter(id, 3));

        var conversation = session.ConversationSnapshot();
        // system(1) + цель(3) остаётся последней; всё после неё срезано.
        Assert.Equal([1, 2, 3], conversation.Select(m => m.Id));
        Assert.Equal(3, _agentStore.LoadHistory(id.Value).Count);
    }

    [Fact]
    public void TruncateAfter_AssistantWithToolCalls_KeepsWholeGroup()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.AddRange(
        [
            Msg(2, ChatRole.User, "задача"),
            new ChatMessage
            {
                Id = 3,
                Role = ChatRole.Assistant,
                Content = "вызываю тулзу",
                ToolCalls = [new ToolCall { Id = "call_a", Name = "shell" }],
            },
            new ChatMessage { Id = 4, Role = ChatRole.Tool, Content = "результат", ToolCallId = "call_a" },
            Msg(5, ChatRole.Assistant, "итог"),
        ]);

        // Откат на assistant с tool_calls: группа (вызов + результат) цела —
        // висячих tool_calls не остаётся; срезан только «итог» после группы.
        Assert.Equal(TruncateFailure.None, _supervisor.TruncateAfter(id, 3));
        Assert.Equal([1, 2, 3, 4], session.ConversationSnapshot().Select(m => m.Id));
    }

    [Fact]
    public void TruncateAfter_System_Rejected()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        Assert.Equal(TruncateFailure.SystemMessage, _supervisor.TruncateAfter(id, 1));
        Assert.Equal(2, session.ConversationSnapshot().Count);
    }

    [Fact]
    public void TruncateAfter_MissingMessage_NotFound()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        Assert.Equal(TruncateFailure.MessageNotFound, _supervisor.TruncateAfter(id, 99));
        Assert.Equal(2, session.ConversationSnapshot().Count);
    }

    [Fact]
    public void TruncateAfter_LastMessage_Noop()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        // Цель — последнее сообщение: удалять нечего, но это не ошибка.
        Assert.Equal(TruncateFailure.None, _supervisor.TruncateAfter(id, 2));
        Assert.Equal(2, session.ConversationSnapshot().Count);
    }

    [Fact]
    public void TruncateAfter_RaisesHistoryChanged()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));
        session.Conversation.Add(Msg(3, ChatRole.Assistant, "ответ"));

        AgentId? raised = null;
        _supervisor.HistoryChanged += aid => raised = aid;

        Assert.Equal(TruncateFailure.None, _supervisor.TruncateAfter(id, 2));
        Assert.Equal(id, raised);
    }

    [Fact]
    public void EditMessage_RaisesHistoryChanged()
    {
        var id = SpawnWorker();
        var session = _supervisor.GetSession(id);
        session.Conversation.Add(Msg(2, ChatRole.User, "вопрос"));

        AgentId? raised = null;
        _supervisor.HistoryChanged += aid => raised = aid;

        Assert.True(_supervisor.EditMessage(id, 2, "правка", null));
        Assert.Equal(id, raised);
    }

    // — Реролл —

    [Fact]
    public async Task Reroll_ReplacesLastAssistant()
    {
        var id = SpawnWorker();
        _llm.EnqueueText("первый ответ");
        await _supervisor.RunTurnAsync(id);

        _llm.EnqueueText("второй ответ");
        var (ok, message) = await _supervisor.RerollLastAsync(id);

        Assert.True(ok, message);
        var conversation = _supervisor.GetSession(id).ConversationSnapshot();
        var last = conversation[^1];
        Assert.Equal(ChatRole.Assistant, last.Role);
        Assert.Equal("второй ответ", last.Content);
        Assert.Equal(2, conversation.Count); // system + новый assistant (старый срезан)
    }

    [Fact]
    public async Task Reroll_NoAssistant_Fails()
    {
        var id = SpawnWorker();
        var (ok, message) = await _supervisor.RerollLastAsync(id);
        Assert.False(ok);
        Assert.Contains("Нет assistant", message);
    }

    [Fact]
    public async Task Reroll_UnknownAgent_Fails()
    {
        var (ok, _) = await _supervisor.RerollLastAsync(AgentId.New());
        Assert.False(ok);
    }
}