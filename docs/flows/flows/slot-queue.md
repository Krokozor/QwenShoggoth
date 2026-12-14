# Место агента в очереди · `queue`

[Карта](../INDEX.md) · [Схема](../index.html#queue) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/queue.md) · [JSON 1](../graph/queue-1.json) · [JSON 2](../graph/queue-2.json)

У локальной очереди и шлюза разный состав ожидающих. Карточка показывает подтверждённое место на текущем этапе.

- **Владелец состояния** — PriorityGate задаёт порядок в Shoggoth. Шлюз рассчитывает позицию на удалённом сервере. SlotManager связывает её с агентом.
- **Вход** — Запрос агента с выбранным сервером и приоритетом.
- **Выход** — Место с единицы и число запросов впереди либо отсутствие подтверждённой позиции.
- **Правило** — Получение позиции не создаёт новую генерацию и не резервирует слот.
- **Сбой или отмена** — При сбое опроса клиент снимает индикатор и продолжает читать исходный ответ.

**Интерфейсы**

- [ILlmClient](../interfaces/ILlmClient.md)

**Рядом**

- [Выбор модели и срок аренды слота](slot-manager.md)
- [От запроса агента до ответа модели](inference.md)
- [Поток ответа в чате](live.md)
- [Повтор, отмена и завершение хода](retry-policy.md)

## Участники

- **A** Супервайзер · `AgentSupervisor`
- **B** Выбор сервера · `SlotManager`
- **C** Аренда · `SlotLeaseLlmClient`
- **D** Очередь · `PriorityGate`
- **E** Клиент сервера · `ILlmClient`
- **F** Шлюз · `GET /v1/queue`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · B → D** · Вызов · Связать ожидание с агентом\
`AcquireForRouteAsync → gate.AcquireAsync(priority, agentId, token)` · `src/Shoggoth.Core/Slots/SlotManager.Gateway.cs:56-66`

**02 · B → D** · Вызов · Найти локальное место\
`PositionOf(agentId) → int?` · `src/Shoggoth.Core/Slots/PriorityGate.cs:174-189`

**03 · C → E** · Вызов · Передать обработчик позиции\
`LlmRequest.ReportGatewayPosition → GatewayWait.Update` · `src/Shoggoth.Core/Slots/SlotManager.cs:721-724`

**04 · E → F** · Вызов · Пометить попытку генерации\
`SendForStreamAsync → X-Shoggoth-Queue-Id` · `src/Shoggoth.Infrastructure/Llm/GatewayQueue.cs:13-33`

**05 · E → F** · Вызов · Проверить место на шлюзе\
`ReadQueueAsync → GET queue` · `src/Shoggoth.Infrastructure/Llm/GatewayQueue.cs:71-90`

**06 · E → C** · Событие · Сообщить подтверждённое место\
`ObserveQueueAsync → report(position) → report(null)` · `src/Shoggoth.Infrastructure/Llm/GatewayQueue.cs:35-69`

**07 · C → B** · Запись · Обновить позицию конкретного потока\
`GatewayWait.Update → NotifyQueueChanged` · `src/Shoggoth.Core/Slots/SlotQueue.cs:32-53`

**08 · A → B** · Вызов · Прочитать текущее ожидание\
`SlotManager.QueueFor(agentId) → SlotWait?` · `src/Shoggoth.Core/Slots/SlotQueue.cs:6-30`

**09 · A → A** · Ответ · Показать ожидание в интерфейсе и инструментах\
`AgentSupervisor.QueueFor · SlotQueueChanged` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:433-439`

## Связанные тесты

- Приоритет, FIFO и отмена меняют локальное место. `tests/Shoggoth.Core.Tests/QueueStatusTests.cs:23-54`
- Выдача слота на шлюзе снимает позицию до первого токена. `tests/Shoggoth.Core.Tests/QueueStatusTests.cs:70-114`
- Медленная загрузка промпта не останавливает опрос раньше времени. `tests/Shoggoth.Core.Tests/QueueStatusTests.cs:184-211`

## Методы C# в диапазонах шагов

- 01 · [SlotManager.AcquireForRouteAsync · 56-66](../catalog/methods-7.md#method-141)
- 02 · [PriorityGate.PositionOf · 174-182](../catalog/methods-6.md#method-117)
- 02 · [PriorityGate.Waiter.Precedes · 188-189](../catalog/methods-6.md#method-120)
- 03 · [SlotManager.SlotLeaseLlmClient.StreamAsync · 673-829](../catalog/methods-8.md#method-150)
- 04 · [OpenAiLlmClient.SendForStreamAsync · 13-33](../catalog/methods-6.md#method-108)
- 05 · [OpenAiLlmClient.ReadQueueAsync · 71-90](../catalog/methods-6.md#method-107)
- 06 · [OpenAiLlmClient.ObserveQueueAsync · 35-69](../catalog/methods-5.md#method-105)
- 07 · [SlotManager.GatewayWait.Dispose · 52-52](../catalog/methods-7.md#method-143)
- 07 · [SlotManager.GatewayWait.Update · 38-50](../catalog/methods-7.md#method-144)
- 07 · [SlotManager.NotifyQueueChanged · 32-32](../catalog/methods-7.md#method-146)
- 08 · [SlotManager.QueueFor · 20-30](../catalog/methods-7.md#method-147)
- 09 · [AgentSupervisor.QueueFor · 433-433](../catalog/methods-2.md#method-21)
