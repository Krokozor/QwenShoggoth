# От сообщения до хода агента · `turn`

[Карта](../INDEX.md) · [Схема](../index.html#turn) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/turn.md) · [JSON 1](../graph/turn-1.json) · [JSON 2](../graph/turn-2.json)

Чат и API передают сообщение в очередь конкретной сессии. Сигнал пробуждения несёт только идентификатор агента, а содержимое забирает начавшийся ход.

- **Владелец состояния** — AgentSession хранит входящие и разговор, AgentSupervisor управляет пробуждением и занятостью агента.
- **Вход** — AgentInbox принимает AgentId, текст, отправителя и необязательный список ChatAttachment.
- **Выход** — RunTurnAsync возвращает TurnOutcome с результатом хода, ошибкой либо признаком отмены или занятости.
- **Правило** — При подключённом хранилище DrainInbox записывает историю до очистки входящих.
- **Сбой или отмена** — Если запись истории при чтении очереди не удалась, DrainInbox откатывает добавление в разговор и сохраняет очередь.

**Интерфейсы**

- [IAgentStore](../interfaces/IAgentStore.md)
- [IEventLog](../interfaces/IEventLog.md)
- [ILlmClient](../interfaces/ILlmClient.md)

**Рядом**

- [История и восстановление](state.md)
- [Генерация и выполнение инструментов](agent-loop.md)
- [От изображения до запроса модели](attachments.md)

## Участники

- **A** Чат · `AgentChat.razor`
- **B** HTTP API · `Api`
- **C** Супервайзер · `AgentSupervisor`
- **D** Входящие · `AgentInbox`
- **E** Сессия · `AgentSession`
- **F** Пробуждения · `Channel<AgentId>`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → C** · Вызов · Из чата\
`Send(AgentId, string, "human", attachments: IReadOnlyList<ChatAttachment>?)` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:1223-1253`

**02 · B → B** · Вызов · Вход через API\
`POST /api/agents/{id}/messages · SendMessageRequest(Text, From, Attachments)` · `src/Shoggoth.Host/Api.cs:583-635`

**03 · B → C** · Вызов · Передать проверенное сообщение\
`Supervisor.Send(session.Agent.Id, request.Text, from, attachments: attachments) → HTTP 200 { ok = true }` · `src/Shoggoth.Host/Api.cs:637-652`

**04 · C → D** · Вызов · Передать в очередь\
`AgentInbox.Send(AgentId id, string text, string from, bool wake, IReadOnlyList<ChatAttachment>? attachments)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1276-1282`

**05 · D → E** · Запись · Сохранить входящее\
`Queue<InboxMessage>.Enqueue(message) → PersistInbox(session)` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:91-111`

**06 · D → E** · Событие · Сообщить об ожидании\
`AgentState.Idle → Waiting · SessionsChanged · DomainEventTypes.MessageEnqueued` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:113-143`

**07 · D → F** · Событие · Если wake включён\
`Wake(AgentId id) → _wakeQueue.Writer.TryWrite(id)` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:145-148`

**08 · F → C** · Вызов · Прочитать сигнал\
`RunWakeLoopAsync(CancellationToken) → RunUntilIdleAsync(id, cancellationToken)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1319-1343`

**09 · C → E** · Вызов · Проверить очередь под защитой\
`_turnGates.AcquireAsync(id.Value, cancellationToken) → session.Inbox.Count` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2301-2328`

**10 · C → E** · Вызов · Начать ход один раз\
`RunTurnAsync(AgentId, CancellationToken, bool suppressFinalTextRouting) → Task<TurnOutcome>` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1386-1410`

**11 · C → D** · Вызов · Забрать пакет на старте\
`DrainInbox(AgentSession session, Action<AgentSession> persistHistory) → bool hasNonHumanSource` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1473-1493`

**12 · D → E** · Запись · Перенести в историю\
`InboxMessage → ChatMessage { Role = User, From, DeliveryId, Attachments } → PersistHistory → PersistInbox` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:258-286`

**13 · C → C** · Вызов · Подготовить вызов модели\
`AcquireOrReuseTurnLease(session) → MigratingTurnClient → BuildLoopRequest(session, migrator, llmModel, llmServerId, llmVision)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1495-1521`

**14 · C → C** · Ответ · После возврата из хода\
`TurnOutcome.Busy · TurnOutcome.Error · TurnOutcome.Canceled · _turnGates.Release` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2328-2349`

## Связанные тесты

- Сообщение во время генерации попадает в следующий ход. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:137-171`
- Сохранённая очередь очищается после переноса в историю. `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:311-327`
- Продолжение с пустой очередью завершает ход без ошибки. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:122-135`

## Методы C# в диапазонах шагов

- 02, 03 · [Api.MapShoggothApi · 34-810](../catalog/methods-2.md#method-33)
- 04 · [AgentSupervisor.Send · 1276-1282](../catalog/methods-2.md#method-29)
- 05, 06, 07 · [AgentInbox.Send · 73-149](../catalog/methods-1.md#method-3)
- 08 · [AgentSupervisor.RunWakeLoopAsync · 1319-1343](../catalog/methods-2.md#method-28)
- 09, 14 · [AgentSupervisor.RunUntilIdleAsync · 2301-2350](../catalog/methods-2.md#method-27)
- 10 · [AgentSupervisor.RunTurnAsync · 1386-1420](../catalog/methods-2.md#method-26)
- 11, 13 · [AgentSupervisor.RunClaimedTurnAsync · 1422-1755](../catalog/methods-2.md#method-25)
- 12 · [AgentInbox.DrainInbox · 258-288](../catalog/methods-1.md#method-1)
