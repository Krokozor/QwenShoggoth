# Поручение и возврат отчёта · `delegation`

[Карта](../INDEX.md) · [Схема](../index.html#delegation) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/delegation.md) · [JSON 1](../graph/delegation-1.json) · [JSON 2](../graph/delegation-2.json)

При назначении карточки руководитель получает отчёт асинхронно через входящие. При delegate_task вызывающий инструмент сам ожидает завершения одного хода и возвращает его результат.

- **Владелец состояния** — AgentSupervisor управляет сеансами и связью SpawnedBy, а KanbanService хранит назначение исполнителя.
- **Вход** — SpawnAgentTool получает профиль и необязательный ID задачи, DelegateTaskTool принимает текст разового поручения.
- **Выход** — Отчёт подчинённого поступает руководителю как InboxMessage, при синхронном delegate_task текст возвращается результатом инструмента.
- **Правило** — При delegate_task прямой запуск хода отключает фоновое пробуждение и повторную доставку отчёта руководителю.
- **Сбой или отмена** — Если назначение после создания агента завершается ошибкой, SpawnAndAssignAsync вызывает Kill и повторно выбрасывает исключение.

**Интерфейсы**

- [ITool](../interfaces/ITool.md)
- [IAgentStore](../interfaces/IAgentStore.md)
- [ITaskBoard](../interfaces/ITaskBoard.md)
- [IEventLog](../interfaces/IEventLog.md)
- [IGitService](../interfaces/IGitService.md)

**Рядом**

- [От сообщения до хода агента](agent-turn.md)
- [Канбан и история карточки](board.md)
- [От назначения задачи до слияния](git.md)

## Участники

- **A** Руководитель · `AgentSession`
- **B** Инструменты · `ManagementTools`
- **C** Супервайзер · `AgentSupervisor`
- **D** Доска · `KanbanService`
- **E** Исполнитель · `AgentSession`
- **F** Входящие · `AgentInbox`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Создать исполнителя\
`spawn_agent · profile_id, task_id, task_note, first_message, gateway_model → SpawnAgentTool.ExecuteAsync(argumentsJson, context, cancellationToken)` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:316-347`

**02 · B → C** · Вызов · Проверить и создать сессию\
`SpawnAndAssignAsync → Task<AgentId> · Spawn(profileId, name, persistent, …) → AgentId` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:556-588`

**03 · B → C** · Вызов · Или выбрать существующего\
`assign_task(task_id, agent) → AssignTask(session.Agent.Id, taskId, context.Actor, cancellationToken: cancellationToken)` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:255-283`

**04 · C → D** · Запись · Связать задачу с исполнителем\
`TryBeginTurn() → EnsureWorktreeAsync(...) → KanbanService.Assign(taskId, id, actor)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2376-2432`

**05 · C → F** · Вызов · Отправить одно задание\
`BuildAssignmentMessage(taskId, TaskCard) → Send(id, message, from: actor)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2434-2468`

**06 · F → E** · Запись · Запустить автономный ход\
`DrainInbox(session, persistHistory) → bool hasNonHumanSource` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:258-286`

**07 · E → C** · Ответ · Определить адресата ответа\
`RouteFinalText(AgentSession, string text, bool suppressPush, bool isUserTurn) → FinalTextRoute` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1930-1993`

**08 · C → A** · Событие · Вернуть отчёт через входящие\
`BuildSubordinateStatus(spawner) → EnqueueToAgent(spawner, InboxMessage) → Wake(spawner)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1999-2019`

**09 · C → A** · Особый случай · Если исполнитель сообщил сбой\
`NotifySpawnerOfFailure(session, outcome) → AgentTurnFailed · AttentionSignalKind.Failure · InboxMessage` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2042-2101`

**10 · B → C** · Вызов · Отдельная ветка делегирования\
`delegate_task · task, profile, name, slot_priority → Send(id, task, context.Actor, wake: false) → RunTurnAsync(id, cancellationToken, suppressFinalTextRouting: true)` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:827-865`

**11 · C → B** · Ответ · Получить исход и отчёт\
`TurnOutcome · FindSession(id)?.LastReport ?? outcome.FinalText · Kill(id)` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:862-897`

**12 · B → A** · Ответ · Вернуть ответ руководителю\
`DelegateTaskTool.ExecuteAsync(…) → Task<string>` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:873-897`

## Связанные тесты

- Уточнение к карточке включается в единое сообщение задания. `tests/Shoggoth.Core.Tests/ManagementToolsTests.cs:416-434`
- Автономный ход сохраняет доставку руководителю при FinalAnswerToUser. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:538-557`
- Синхронное делегирование возвращает отчёт без второго сообщения во входящих. `tests/Shoggoth.Core.Tests/ProtocolToolsTests.cs:70-93`

## Методы C# в диапазонах шагов

- 01 · [SpawnAgentTool.ExecuteAsync · 316-364](../catalog/methods-7.md#method-139)
- 02 · [AgentSupervisor.SpawnAndAssignAsync · 556-588](../catalog/methods-2.md#method-30)
- 03 · [AssignTaskTool.ExecuteAsync · 252-283](../catalog/methods-2.md#method-34)
- 04, 05 · [AgentSupervisor.AssignTask · 2368-2444](../catalog/methods-1.md#method-12)
- 05 · [AgentSupervisor.BuildAssignmentMessage · 2452-2468](../catalog/methods-1.md#method-13)
- 06 · [AgentInbox.DrainInbox · 258-288](../catalog/methods-1.md#method-1)
- 07, 08 · [AgentSupervisor.RouteFinalText · 1930-2019](../catalog/methods-2.md#method-24)
- 09 · [AgentSupervisor.NotifySpawnerOfFailure · 2046-2107](../catalog/methods-1.md#method-19)
- 10, 11, 12 · [DelegateTaskTool.ExecuteAsync · 827-897](../catalog/methods-3.md#method-46)
