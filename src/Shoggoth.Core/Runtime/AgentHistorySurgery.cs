using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Правка tool-вызова внутри assistant-сообщения (ручная чистка истории при
/// зацикливании агента): новые аргументы и/или удаление вызова вместе с его
/// tool-результатом.
/// </summary>
/// <param name="Index">Позиция вызова в <see cref="ChatMessage.ToolCalls"/>.</param>
/// <param name="ArgumentsJson">Новый raw JSON аргументов; null — не менять.
/// Пустая строка нормализуется в "{}".</param>
/// <param name="Remove">Удалить вызов (и его tool-результат) из истории.</param>
public sealed record ToolCallEdit(int Index, string? ArgumentsJson, bool Remove);

/// <summary>
/// Исход отката от сообщения (хирургия истории). UI показывает точную причину
/// вместо единого «агент занят или system-сообщение» — иначе отказ «сообщение
/// уже удалено» читается как «агент занят» и сбивает с толку.
/// </summary>
public enum TruncateFailure
{
    /// <summary>Откат выполнен.</summary>
    None,

    /// <summary>Агент в ходе (мутация разговора параллельна циклу).</summary>
    AgentBusy,

    /// <summary>Сессия не найдена (агент убит).</summary>
    AgentNotFound,

    /// <summary>Сообщение не найдено (уже удалено откатом/правкой).</summary>
    MessageNotFound,

    /// <summary>System — основание разговора, не удаляется (инвариант QP).</summary>
    SystemMessage,
}

/// <summary>
/// Хирургия истории (QP-паттерны: правка / откат / реролл) — вынесено из
/// AgentSupervisor (аудит, разрез бог-класса). Работает по <see cref="AgentSession"/>:
/// мутации разговора — под <c>ConversationGate</c> сессии (порядок локов:
/// InboxGate → ConversationGate), снимки для персиста — через ConversationSnapshot.
/// Реролл проводит ход колбэком супервайзера (<c>continueTurn</c>) — цикл агента
/// остаётся в супервайзере, здесь только срезка хвоста и запуск.
/// </summary>
public sealed class AgentHistorySurgery
{
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly IAgentStore? _store;
    private readonly Func<AgentId, Task<TurnOutcome>> _continueTurn;
    private readonly Action<AgentId>? _historyChanged;

    public AgentHistorySurgery(
        Func<AgentId, AgentSession?> findSession,
        IAgentStore? store,
        Func<AgentId, Task<TurnOutcome>> continueTurn,
        Action<AgentId>? historyChanged = null)
    {
        _findSession = findSession;
        _store = store;
        _continueTurn = continueTurn;
        _historyChanged = historyChanged;
    }

    /// <summary>
    /// Оверрайд усилия размышления сессии (QP: комбо у ввода, write-through).
    /// Null — значение из профиля. Действует со следующего хода.
    /// </summary>
    public void SetReasoningEffort(AgentId agentId, string? effort)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return;
        }

        session.ReasoningEffortOverride = effort;
        _store?.SaveState(SessionRecordMapper.ToRecord(session));
    }

    /// <summary>
    /// Правка сообщения (QP EditMessageWindow): человек правит контент и мысли,
    /// а также tool-вызовы (аргументы/удаление — ручная чистка истории при
    /// зацикливании агента). Только когда агент не в ходе (иначе цикл мутирует
    /// разговор параллельно). ID не переиспользуются (§16.16) — правка не
    /// трогает структуру сообщений.
    /// </summary>
    /// <param name="toolEdits">Правки tool-вызовов (null/пусто — не трогать).
    /// Валидируются атомарно: выход за границу списка или невалидный JSON
    /// аргументов отклоняет всю правку (иначе часть вызовов обновилась бы,
    /// часть нет).</param>
    public bool EditMessage(AgentId agentId, int messageId, string content, string? reasoning,
        IReadOnlyList<ToolCallEdit>? toolEdits = null)
    {
        var session = _findSession(agentId);
        if (session is null || session.Running)
        {
            return false;
        }

        lock (session.ConversationGate)
        {
            var message = session.Conversation.FirstOrDefault(m => m.Id == messageId);
            if (message is null)
            {
                return false;
            }

            // Валидация tool-правок ДО мутаций (атомарность).
            if (toolEdits is { Count: > 0 })
            {
                foreach (var edit in toolEdits)
                {
                    if (edit.Index < 0 || edit.Index >= message.ToolCalls.Count ||
                        !IsValidToolArguments(edit.ArgumentsJson))
                    {
                        return false;
                    }
                }
            }

            message.Content = content;
            message.Reasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning;
            message.Evidence = null;
            message.OutputReceipt = null;
            message.DurationMs = null;

            ApplyToolEdits(session, message, toolEdits);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью — счётчик персиста = длина.
        session.HistoryPersistedCount = session.Conversation.Count;

        // История изменилась — оповестить UI: страницы с кэшированным списком
        // сообщений (/workspace) иначе показывают старый разговор до
        // перезагрузки страницы.
        _historyChanged?.Invoke(agentId);
        return true;
    }

    /// <summary>
    /// Валиден ли raw JSON аргументов tool-вызова. Пусто/null — валидно (null —
    /// «не менять», пустое нормализуется в "{}"). Невалидный JSON отклоняется:
    /// сервер отверг бы запрос с такими аргументами на следующем ходе.
    /// </summary>
    public static bool IsValidToolArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Применение tool-правок (вызовы уже провалидированы): замена аргументов
    /// и удаление вызовов ВМЕСТЕ с их tool-результатами. Результат вызова
    /// позиции i лежит в непрерывном блоке Tool после assistant-сообщения на
    /// позиции owner+1+i (конвенция ToolMessagePair) — без удаления результата
    /// в истории остались бы висячие tool-ответы, сервер отклонил бы запрос.
    /// </summary>
    private static void ApplyToolEdits(AgentSession session, ChatMessage message,
        IReadOnlyList<ToolCallEdit>? toolEdits)
    {
        if (toolEdits is not { Count: > 0 })
        {
            return;
        }

        var removed = new HashSet<int>();
        foreach (var edit in toolEdits)
        {
            if (edit.Remove)
            {
                removed.Add(edit.Index);
                continue;
            }

            if (edit.ArgumentsJson is { } arguments)
            {
                var old = message.ToolCalls[edit.Index];
                message.ToolCalls[edit.Index] = new ToolCall
                {
                    Id = old.Id,
                    Name = old.Name,
                    ArgumentsJson = string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments,
                };
            }
        }

        if (removed.Count == 0)
        {
            return;
        }

        // Результаты удаляемых вызовов собираем ДО мутаций (индексы сдвинутся).
        // Позиционная оценка (owner+1+i) сверяется с ToolCallId вызова: если
        // конвенция ToolMessagePair нарушена (битая история после крах/ручной
        // правки), удаляем только ТОЧНОЕ совпадение — чужой tool-ответ не трогаем.
        var ownerIndex = session.Conversation.IndexOf(message);
        var orphaned = new List<ChatMessage>();
        foreach (var index in removed)
        {
            var callId = message.ToolCalls[index].Id;
            var resultIndex = ownerIndex + 1 + index;
            if (resultIndex < session.Conversation.Count &&
                session.Conversation[resultIndex] is { Role: ChatRole.Tool } candidate &&
                candidate.ToolCallId == callId)
            {
                orphaned.Add(candidate);
            }
        }

        for (var i = message.ToolCalls.Count - 1; i >= 0; i--)
        {
            if (removed.Contains(i))
            {
                message.ToolCalls.RemoveAt(i);
            }
        }

        foreach (var orphan in orphaned)
        {
            session.Conversation.Remove(orphan);
        }
    }

    /// <summary>
    /// Откат от сообщения (QP ChatLog.RemoveFrom): удалить сообщение и всё после.
    /// Группа tool_calls не рвётся: если цель — tool-ответ, откат идёт до
    /// assistant-сообщения, чьи вызовы он закрывает (иначе в разговоре остались
    /// висячие tool_calls — сервер отклонит). System не удаляется. ID счётчик
    /// не откатывается (§16.16: ID не переиспользуются).
    /// </summary>
    /// <returns><see cref="TruncateFailure.None"/> при успехе; иначе точная причина отказа.</returns>
    public TruncateFailure TruncateFrom(AgentId agentId, int messageId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return TruncateFailure.AgentNotFound;
        }

        if (session.Running)
        {
            return TruncateFailure.AgentBusy;
        }

        lock (session.ConversationGate)
        {
            var index = session.Conversation.FindIndex(m => m.Id == messageId);
            if (index < 0)
            {
                return TruncateFailure.MessageNotFound;
            }

            // Хвост не может начинаться с tool-ответа — поднимаемся к владельцу
            // группы вызовов.
            while (index > 0 && session.Conversation[index].Role == ChatRole.Tool)
            {
                index--;
            }

            // System — основание разговора, не удаляется (инвариант QP ChatLog).
            if (index == 0 && session.Conversation[0].Role == ChatRole.System)
            {
                return TruncateFailure.SystemMessage;
            }

            session.Conversation.RemoveRange(index, session.Conversation.Count - index);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью (длина уменьшилась) —
        // счётчик персиста синхронизирован.
        session.HistoryPersistedCount = session.Conversation.Count;

        // Откат изменил историю — оповестить UI (иначе кэш сообщений на
        // страницах остаётся старым до перезагрузки; см. EditMessage).
        _historyChanged?.Invoke(agentId);
        return TruncateFailure.None;
    }

    /// <summary>
    /// Откат ДО сообщения (кнопка «откат»): удалить всё, что строго после
    /// сообщения, — само сообщение остаётся последним. Группа tool_calls не
    /// рвётся: assistant-сообщение с вызовами живёт только вместе со своими
    /// tool-результатами (иначе в разговоре останутся висячие tool_calls —
    /// сервер отклонит), удаляется всё после группы. System не удаляется.
    /// ID счётчик не откатывается (§16.16: ID не переиспользуются).
    /// Отличие от <see cref="TruncateFrom"/>: тот удаляет сообщение ВКЛЮЧИТЕЛЬНО
    /// (нужен рероллу), этот — сохраняет цель и режет только хвост.
    /// </summary>
    /// <returns><see cref="TruncateFailure.None"/> при успехе; иначе точная причина отказа.</returns>
    public TruncateFailure TruncateAfter(AgentId agentId, int messageId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return TruncateFailure.AgentNotFound;
        }

        if (session.Running)
        {
            return TruncateFailure.AgentBusy;
        }

        lock (session.ConversationGate)
        {
            var index = session.Conversation.FindIndex(m => m.Id == messageId);
            if (index < 0)
            {
                return TruncateFailure.MessageNotFound;
            }

            // System — основание разговора, не удаляется (инвариант QP ChatLog).
            if (session.Conversation[index].Role == ChatRole.System)
            {
                return TruncateFailure.SystemMessage;
            }

            // Точка отреза: всё строго после неё удаляется. Tool-группа не рвётся.
            var cut = index + 1;
            var target = session.Conversation[index];
            if (target.Role == ChatRole.Tool)
            {
                // Цель — tool-ответ: сохраняем весь смежный блок tool-ответов
                // (владельца вызовов и соседние результаты группы резать нельзя).
                var end = index;
                while (end + 1 < session.Conversation.Count
                       && session.Conversation[end + 1].Role == ChatRole.Tool)
                {
                    end++;
                }

                cut = end + 1;
            }
            else if (target.Role == ChatRole.Assistant && target.ToolCalls.Count > 0)
            {
                // Assistant с вызовами живёт только со своими результатами.
                while (cut < session.Conversation.Count
                       && session.Conversation[cut].Role == ChatRole.Tool)
                {
                    cut++;
                }
            }

            if (cut >= session.Conversation.Count)
            {
                // Удалять нечего — сообщение (вместе с группой) уже последнее.
                return TruncateFailure.None;
            }

            session.Conversation.RemoveRange(cut, session.Conversation.Count - cut);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью (длина уменьшилась) —
        // счётчик персиста синхронизирован.
        session.HistoryPersistedCount = session.Conversation.Count;

        // Откат изменил историю — оповестить UI (иначе кэш сообщений на
        // страницах остаётся старым до перезагрузки; см. EditMessage).
        _historyChanged?.Invoke(agentId);
        return TruncateFailure.None;
    }

    /// <summary>
    /// Очистка разговора до system-промпта (тулза clear_agent_history): удалить
    /// все сообщения кроме ведущего system (основание разговора, тот же инвариант
    /// что у откатов). Юзкейс: директор выдаёт настроенному агенту свежую задачу —
    /// старый контекст протечка и мешает. Inbox чистит вызывающий (супервайзер):
    /// старые задания не должны течь в новый контекст.
    /// </summary>
    /// <returns>Причина отказа и число удалённых сообщений.</returns>
    public (TruncateFailure Failure, int Removed) ClearToSystem(AgentId agentId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return (TruncateFailure.AgentNotFound, 0);
        }

        if (session.Running)
        {
            return (TruncateFailure.AgentBusy, 0);
        }

        int removed;
        lock (session.ConversationGate)
        {
            // System — основание разговора, не удаляется (инвариант QP ChatLog).
            var keep = session.Conversation.Count > 0
                       && session.Conversation[0].Role == ChatRole.System
                ? 1
                : 0;
            removed = session.Conversation.Count - keep;
            if (removed > 0)
            {
                session.Conversation.RemoveRange(keep, removed);
            }
        }

        if (removed == 0)
        {
            // Уже чисто — файл не перепишем, UI не дёрнем.
            return (TruncateFailure.None, 0);
        }

        _store?.SaveHistory(agentId.Value, session.ConversationSnapshot());

        // Полный SaveHistory выровнял файл с памятью — счётчик персиста синхронизирован.
        session.HistoryPersistedCount = session.Conversation.Count;

        // История изменилась — оповестить UI (см. EditMessage/TruncateFrom).
        _historyChanged?.Invoke(agentId);
        return (TruncateFailure.None, removed);
    }

    /// <summary>
    /// Реролл последнего assistant-сообщения (QP: rollback + regenerate):
    /// срезать его (и всё после) и провести ход по текущему разговору.
    /// </summary>
    public async Task<(bool Ok, string Message)> RerollLastAsync(AgentId agentId)
    {
        var session = _findSession(agentId);
        if (session is null)
        {
            return (false, "Агент не найден");
        }

        if (session.Running)
        {
            return (false, "Агент занят: реролл возможен в простое");
        }

        int targetId;
        int removedCount;
        lock (session.ConversationGate)
        {
            var index = -1;
            for (var i = session.Conversation.Count - 1; i >= 0; i--)
            {
                if (session.Conversation[i].Role == ChatRole.Assistant)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                return (false, "Нет assistant-сообщения для реролла");
            }

            targetId = session.Conversation[index].Id;
            removedCount = session.Conversation.Count - index;
        }

        if (TruncateFrom(agentId, targetId) != TruncateFailure.None)
        {
            return (false, "Откат не выполнен: агент занят или сообщение не найдено");
        }

        var outcome = await _continueTurn(agentId);
        if (outcome.Error is not null)
        {
            return (false, $"Реролл: ход завершился ошибкой: {outcome.Error}");
        }

        // Честность: если после ответа человек успел написать сообщение,
        // оно срезается вместе с ответом — статус должен это говорить.
        return removedCount > 1
            ? (true,
                $"Реролл выполнен: срезано {removedCount} сообщений (ответ и всё после него), сгенерировано заново")
            : (true, "Реролл выполнен: сообщение сгенерировано заново");
    }
}
