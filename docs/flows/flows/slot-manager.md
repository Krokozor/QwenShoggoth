# Выбор модели и срок аренды слота · `slot`

[Карта](../INDEX.md) · [Схема](../index.html#slot) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/slot.md) · [JSON 1](../graph/slot-1.json) · [JSON 2](../graph/slot-2.json)

Выбор сервера создаёт клиент хода. Реальная ёмкость расходуется при первом запросе, а право на слот может сохраняться между запросами и в отдельных случаях между ходами.

- **Владелец состояния** — SlotManager хранит серверы, PriorityGate ведёт очередь, AgentSession может удерживать аренду между ходами.
- **Вход** — AgentSupervisor передаёт закреплённый ServerId, приоритет SlotPriority и идентификатор агента.
- **Выход** — TurnSlotLease связывает выбранный ServerEndpoint с клиентом ILlmClient на время хода.
- **Правило** — Новая аренда занимает слот при первом запросе, а при равном приоритете PriorityGate обслуживает ожидающих по порядку.
- **Сбой или отмена** — При истечении SlotWaitTimeout без отмены хода клиент выбрасывает SlotWaitTimeoutException.

**Интерфейсы**

- [ILlmClient](../interfaces/ILlmClient.md)
- [IEventLog](../interfaces/IEventLog.md)

**Рядом**

- [От запроса агента до ответа модели](inference.md)
- [Как шлюз обновляет список моделей](discovery.md)
- [Повтор, отмена и завершение хода](retry-policy.md)
- [Место агента в очереди](slot-queue.md)

## Участники

- **A** Супервайзер · `AgentSupervisor`
- **B** Выбор сервера · `SlotManager`
- **C** Клиент хода · `MigratingTurnClient`
- **D** Аренда · `SlotLeaseLlmClient`
- **E** Очередь · `PriorityGate`
- **F** Клиент сервера · `ILlmClient`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → A** · Вызов · Проверить прошлую аренду\
`AcquireOrReuseTurnLease(AgentSession) → SlotManager.TurnSlotLease` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2705-2720`

**02 · A → B** · Вызов · Если нужна новая аренда\
`AcquireTurnLease(string? pinnedServerId, int slotPriority, string? agentId) → TurnSlotLease` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2754-2799`

**03 · B → B** · Вызов · Выбрать доступный сервер\
`ResolveEndpoint(string? pinnedServerId) → ServerEndpoint · HasFreeSlot(endpoint)` · `src/Shoggoth.Core/Slots/SlotManager.cs:309-342`

**04 · B → A** · Ответ · Вернуть клиент с арендой\
`SlotLeaseLlmClient(client, endpoint.Id, endpoint.GatewayManaged, gate, slotPriority, agentId, owner, holdSlot: true) → TurnSlotLease` · `src/Shoggoth.Core/Slots/SlotManager.cs:375-398`

**05 · A → C** · Вызов · Установить клиент хода\
`MigratingTurnClient(slots, turnLease, pinProvider, slotPriority, agentId) · OnMigrated` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1506-1529`

**06 · C → B** · Вызов · Перед каждым запросом\
`MigrateIfNeeded() → ResolveEndpoint(pin) → AcquireTurnLease(pin, slotPriority, agentId)` · `src/Shoggoth.Core/Slots/MigratingTurnClient.cs:92-138`

**07 · C → D** · Вызов · Применить профиль модели\
`ModelProfiles.Find(lease.Endpoint) → profile.Apply(request, lease.Endpoint, SessionReasoningEffort) → lease.Client.StreamAsync(...)` · `src/Shoggoth.Core/Slots/MigratingTurnClient.cs:61-82`

**08 · D → E** · Вызов · Занять слот при первом запросе\
`Interlocked.CompareExchange(ref _slotHeld, 1, 0) → AcquireSlotAsync(token) → Usage.Acquire(...)` · `src/Shoggoth.Core/Slots/SlotManager.cs:677-707`

**09 · E → E** · Вызов · Если свободных мест нет\
`PriorityGate.AcquireAsync(int priority, string? agentId, CancellationToken) → Task · Waiter(priority, seq, agentId)` · `src/Shoggoth.Core/Slots/PriorityGate.cs:86-127`

**10 · E → D** · Особый случай · Если истёк срок ожидания\
`OperationCanceledException → SlotLeaseLlmClient.AcquireSlotAsync → SlotWaitTimeoutException при таймауте` · `src/Shoggoth.Core/Slots/SlotManager.cs:835-855`

**11 · D → F** · Вызов · После выдачи слота\
`RouteAllows(serverId) → _inner.StreamAsync(request, cancellationToken) → IAsyncEnumerable<LlmChunk>` · `src/Shoggoth.Core/Slots/SlotManager.cs:730-770`

**12 · D → B** · Вызов · Когда поток завершён\
`Usage.Release(agentId, serverId) при !_holdSlot · ReportSuccess(serverId) или ReportFailure(serverId)` · `src/Shoggoth.Core/Slots/SlotManager.cs:782-813`

**13 · A → D** · Вызов · В конце хода\
`migrator.CurrentLease → session.HeldSlotLease или lease.Release()` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1673-1692`

**14 · D → E** · Ответ · Передать освободившееся место\
`ReleaseHeldSlot() → PriorityGate.Release() → CompleteNext() → TaskSource.TrySetResult()` · `src/Shoggoth.Core/Slots/PriorityGate.cs:130-170`

## Связанные тесты

- Смена закрепления освобождает старый слот до следующего потока. `tests/Shoggoth.Core.Tests/HotServerSwitchTests.cs:148-174`
- Отмена в очереди не занимает слот. `tests/Shoggoth.Core.Tests/SlotPrioritizationTests.cs:88-111`
- Несколько потоков хода делят одну аренду до явного освобождения. `tests/Shoggoth.Core.Tests/SlotLifetimeTests.cs:59-79`

## Методы C# в диапазонах шагов

- 01 · [AgentSupervisor.AcquireOrReuseTurnLease · 2705-2720](../catalog/methods-1.md#method-9)
- 02 · [AgentSupervisor.AcquireTurnLeaseForSession · 2754-2762](../catalog/methods-1.md#method-10)
- 02 · [AgentSupervisor.RecordServerFallback · 2769-2800](../catalog/methods-2.md#method-22)
- 03 · [SlotManager.HasFreeSlot · 341-342](../catalog/methods-7.md#method-143)
- 03 · [SlotManager.ResolveEndpoint · 309-334](../catalog/methods-7.md#method-146)
- 04 · [SlotManager.AcquireTurnLease · 375-398](../catalog/methods-7.md#method-140)
- 05, 13 · [AgentSupervisor.RunClaimedTurnAsync · 1430-1763](../catalog/methods-2.md#method-26)
- 06 · [MigratingTurnClient.MigrateIfNeeded · 92-138](../catalog/methods-5.md#method-98)
- 07 · [MigratingTurnClient.StreamAsync · 61-83](../catalog/methods-5.md#method-99)
- 08, 11, 12 · [SlotManager.SlotLeaseLlmClient.StreamAsync · 673-829](../catalog/methods-7.md#method-148)
- 09 · [PriorityGate.AcquireAsync · 86-87](../catalog/methods-6.md#method-112)
- 09 · [PriorityGate.AcquireAsync · 89-127](../catalog/methods-6.md#method-113)
- 10 · [SlotManager.SlotLeaseLlmClient.AcquireSlotAsync · 835-855](../catalog/methods-7.md#method-147)
- 14 · [PriorityGate.CompleteNext · 151-170](../catalog/methods-6.md#method-114)
- 14 · [PriorityGate.Release · 130-145](../catalog/methods-6.md#method-116)
