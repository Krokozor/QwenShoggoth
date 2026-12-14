# Вопрос директора и ответ человека · `human`

[Карта](../INDEX.md) · [Схема](../index.html#human) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/human.md) · [JSON 1](../graph/human-1.json) · [JSON 2](../graph/human-2.json)

Вопрос принадлежит директору, который его задал. Ответ или явный отказ сохраняется во входящих этого агента до подтверждения доставки в журнале.

- **Владелец состояния** — KanbanService ведёт журнал решений, а AgentSupervisor управляет входящими сообщениями автора вопроса.
- **Вход** — Директор передаёт DecisionRequest с массивом SurveyQuestion, человек отвечает текстом или явно отказывает.
- **Выход** — InboxMessage с DecisionId поступает директору, затем событие DecisionAnswered закрывает вопрос.
- **Правило** — Для одного DecisionId повторная доставка не добавляет второе сообщение в очередь автора.
- **Сбой или отмена** — Если сессия автора отсутствует или утратила роль директора, AnswerDecision возвращает false и оставляет вопрос открытым.

**Интерфейсы**

- [IEventLog](../interfaces/IEventLog.md)
- [IAgentStore](../interfaces/IAgentStore.md)

**Рядом**

- [От сообщения до хода агента](agent-turn.md)
- [Сигналы внимания и восстановление](attention.md)
- [История и восстановление](state.md)

## Участники

- **A** Ход директора · `AgentLoop`
- **B** Сеанс · `AgentSupervisor`
- **C** Решения · `KanbanService`
- **D** Журнал · `FileEventLog`
- **E** Опросник · `DecisionInbox.razor`
- **F** Почта агента · `FileAgentStore`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → A** · Вызов · Проверить право на вопрос\
`ToolPolicy.IsTerminalAllowed(AgentProfile, toolName) → bool` · `src/Shoggoth.Core/Tools/ToolPolicy.cs:35-41`

**02 · A → A** · Особый случай · Отклонить неверные данные\
`AskHumanPayload.Validate(json) → string? · BatchResult` · `src/Shoggoth.Core/Agents/AgentLoop.cs:244-275`

**03 · A → B** · Событие · Завершить ход вопросом\
`TerminalToolCalledEvent(Name, ArgumentsJson) → AgentDoneEvent(null)` · `src/Shoggoth.Core/Agents/AgentLoop.cs:288-303`

**04 · B → C** · Вызов · Передать данные автора\
`TerminalRouter.RouteTerminal(session, called) → AskHuman(AgentId, json)` · `src/Shoggoth.Core/Runtime/TerminalRouter.cs:37-45`

**05 · C → D** · Запись · Сохранить вопросы\
`DecisionAsked · HumanDecision(Guid Id, string Agent, DecisionRequest Request)` · `src/Shoggoth.Core/Board/HumanDecisions.cs:106-122`

**06 · D → E** · Ответ · Собрать открытые вопросы\
`HumanDecision.Pending(Project.Events.Read()) → IReadOnlyList<HumanDecision>` · `src/Shoggoth.Host/Components/DecisionInbox.razor:94-115`

**07 · E → B** · Вызов · Отправить ответ или отказ\
`AnswerDecision(Guid id, string? answer) → bool` · `src/Shoggoth.Host/Components/DecisionInbox.razor:148-193`

**08 · B → E** · Особый случай · Если отвечать уже некому\
`HumanDecision.Pending → AgentId · AnswerDecision → false` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1295-1305`

**09 · B → C** · Вызов · Исключить повторный ответ\
`AnswerDecision(Guid id, Action<HumanDecision> deliver) → bool` · `src/Shoggoth.Core/Board/HumanDecisions.cs:125-137`

**10 · B → F** · Запись · При доставке сохранить входящее\
`SaveInbox(agentId, messages) · InboxMessage.DecisionId` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1305-1314`

**11 · C → D** · Событие · Подтвердить доставку\
`ConfirmDecision(Guid id) → DecisionAnswered · {id}` · `src/Shoggoth.Core/Board/HumanDecisions.cs:131-144`

**12 · B → A** · Событие · Разбудить автора\
`SessionsChanged → Wake(session.Agent.Id)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1314-1331`

**13 · B → F** · Запись · В начале хода прочесть очередь\
`AgentInbox.DrainInbox(session, persistHistory) → bool` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:258-285`

**14 · F → B** · Ответ · После сбоя сверить входящие\
`LoadInbox(record.Id) · DecisionId → ConfirmDecision(id)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2575-2592`

## Связанные тесты

- После перезапуска из двух конкурирующих ответов доставляется один. `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:50-78`
- Ограничение по роли и явный отказ человека. `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:104-125`
- Восстановление после сбоя между записью входящих и подтверждением. `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:128-142`

## Методы C# в диапазонах шагов

- 01 · [ToolPolicy.IsTerminalAllowed · 39-41](../catalog/methods-8.md#method-157)
- 02, 03 · [AgentLoop.RunAsync · 22-529](../catalog/methods-1.md#method-8)
- 04 · [TerminalRouter.RouteTerminal · 37-84](../catalog/methods-8.md#method-156)
- 05 · [KanbanService.AskHuman · 106-123](../catalog/methods-4.md#method-75)
- 08, 10, 12 · [AgentSupervisor.AnswerDecision · 1296-1320](../catalog/methods-1.md#method-11)
- 09, 11 · [KanbanService.AnswerDecision · 127-137](../catalog/methods-4.md#method-74)
- 11 · [KanbanService.ConfirmDecision · 139-144](../catalog/methods-4.md#method-76)
- 12 · [AgentSupervisor.RunWakeLoopAsync · 1327-1351](../catalog/methods-2.md#method-28)
- 13 · [AgentInbox.DrainInbox · 258-288](../catalog/methods-1.md#method-1)
- 14 · [AgentSupervisor.RestoreSessions · 2469-2662](../catalog/methods-2.md#method-23)
