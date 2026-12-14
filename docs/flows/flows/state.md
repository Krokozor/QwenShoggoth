# История и восстановление · `state`

[Карта](../INDEX.md) · [Схема](../index.html#state) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/state.md) · [JSON 1](../graph/state-1.json) · [JSON 2](../graph/state-2.json)

Входящие сообщения, история и состояние записываются раздельно. При старте DeliveryId помогает не доставлять одно сообщение дважды.

- **Владелец состояния** — AgentSupervisor восстанавливает AgentSession, а FileAgentStore хранит состояние, историю и входящие каждого агента.
- **Вход** — RestoreSessions читает AgentStateRecord, историю ChatMessage и очередь InboxMessage.
- **Выход** — Восстановленные сеансы получают состояние Idle, агенты с непустой очередью получают сигнал Wake.
- **Правило** — Если DeliveryId входящего сообщения уже есть в истории, восстановление пропускает это сообщение.
- **Сбой или отмена** — При отсутствии профиля AgentSupervisor резервирует ID агента и записывает AgentRestoreSkipped без создания сеанса.

**Интерфейсы**

- [IAgentStore](../interfaces/IAgentStore.md)
- [IEventLog](../interfaces/IEventLog.md)

**Рядом**

- [Запуск и смена проекта](project.md)
- [От сообщения до хода агента](agent-turn.md)
- [Вопрос директора и ответ человека](human.md)

## Участники

- **A** Очередь · `AgentInbox`
- **B** Сессия · `AgentSession`
- **C** Супервайзер · `AgentSupervisor`
- **D** Хранилище · `IAgentStore`
- **E** Файлы · `JSON · JSONL`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → D** · Запись · Сохранить входящие\
`SaveInbox(agentId, IReadOnlyList<InboxMessage>)` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:322-328`

**02 · A → B** · Вызов · Перенести в диалог\
`DrainInbox(AgentSession, Action<AgentSession>) → bool` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:258-286`

**03 · B → C** · Ответ · Снять список сообщений\
`ConversationSnapshot() · HistoryPersistedCount` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1832-1839`

**04 · C → D** · Запись · Записать разницу\
`AppendHistory(agentId, snapshot.Skip(persisted).ToList()) или SaveHistory(agentId, snapshot)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1841-1852`

**05 · D → E** · Запись · Добавить или заменить JSONL\
`WriteJsonl<T> → WriteText · AppendJsonl<T> → AppendText` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:384-397`

**06 · C → D** · Запись · Сохранить итог хода\
`PersistHistory(session) → SaveState(ToRecord(session))` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1731-1742`

**07 · D → E** · Запись · Заменить состояние\
`SaveState(AgentStateRecord) → JsonFileStore.Write(…, WithRedactedReport(record))` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:90-96`

**08 · C → D** · Вызов · После старта загрузить\
`LoadAllStates() → IReadOnlyList<AgentStateRecord>` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2494-2507`

**09 · C → C** · Особый случай · Если профиль отсутствует\
`IEventLog.Append(DomainEventTypes.AgentRestoreSkipped)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2507-2528`

**10 · E → D** · Ответ · Прочитать строки\
`ReadJsonl<T>(relativePath) → IReadOnlyList<T>` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:328-364`

**11 · C → B** · Ответ · Воссоздать диалог\
`LoadHistory(id).ToList() → Conversation · NextMessageId · AgentState.Idle` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2530-2582`

**12 · C → B** · Вызов · Сверить доставку\
`IAgentStore.LoadInbox(id) → session.Inbox.Enqueue(message) · DeliveryId · DecisionId` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2584-2601`

**13 · C → B** · Событие · Вернуть сессию в работу\
`_sessions[session.Agent.Id] = session · Wake(AgentId)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2639-2660`

## Связанные тесты

- Повторный старт и дозапись без дублей `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:288-309`
- Сбой между сохранением и подтверждением решения `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:128-145`
- Пропуск повреждённой строки `tests/Shoggoth.Core.Tests/FileAgentStoreTests.cs:124-141`

## Методы C# в диапазонах шагов

- 01 · [AgentInbox.PersistInbox · 322-328](../catalog/methods-1.md#method-2)
- 02 · [AgentInbox.DrainInbox · 258-288](../catalog/methods-1.md#method-1)
- 03, 04 · [AgentSupervisor.PersistHistory · 1832-1853](../catalog/methods-1.md#method-20)
- 05 · [FileAgentStore.AppendJsonl · 392-398](../catalog/methods-3.md#method-47)
- 05 · [FileAgentStore.WriteJsonl · 384-390](../catalog/methods-3.md#method-51)
- 06 · [AgentSupervisor.RunClaimedTurnAsync · 1430-1763](../catalog/methods-2.md#method-26)
- 07 · [FileAgentStore.SaveState · 90-96](../catalog/methods-3.md#method-49)
- 08, 09, 11, 12, 13 · [AgentSupervisor.RestoreSessions · 2478-2671](../catalog/methods-2.md#method-23)
- 10 · [FileAgentStore.ReadJsonl · 328-365](../catalog/methods-3.md#method-48)
