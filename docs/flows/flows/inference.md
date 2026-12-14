# От запроса агента до ответа модели · `inference`

[Карта](../INDEX.md) · [Схема](../index.html#inference) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/inference.md) · [JSON 1](../graph/inference-1.json) · [JSON 2](../graph/inference-2.json)

Один интерфейс ILlmClient обслуживает прямые подключения и шлюз. Модель и правила отправки определяются перед каждым шагом генерации.

- **Владелец состояния** — MigratingTurnClient хранит текущую аренду, OpenAiLlmClient отслеживает завершение отдельного потока SSE.
- **Вход** — ILlmClient.StreamAsync принимает LlmRequest с сообщениями, инструментами и параметрами модели вместе с CancellationToken.
- **Выход** — AgentLoop получает `IAsyncEnumerable<LlmChunk>` с фрагментами ответа, вызовами инструментов и данными об использовании токенов.
- **Правило** — После первого выданного LlmChunk клиент RetryingLlmClient больше не повторяет этот запрос.
- **Сбой или отмена** — Если поток закончился без [DONE] и без finish_reason, OpenAiLlmClient выбрасывает LlmStreamTruncatedException.

**Интерфейсы**

- [ILlmClient](../interfaces/ILlmClient.md)

**Рядом**

- [Генерация и выполнение инструментов](agent-loop.md)
- [Выбор модели и срок аренды слота](slot-manager.md)
- [Как задание проходит через коннектор](connector.md)

## Участники

- **A** Цикл агента · `AgentLoop`
- **B** Клиент хода · `MigratingTurnClient`
- **C** Аренда · `SlotLeaseLlmClient`
- **D** Повтор запроса · `RetryingLlmClient`
- **E** HTTP-клиент · `OpenAiLlmClient`
- **F** Сервер или шлюз · `chat/completions`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Запросить поток\
`ILlmClient.StreamAsync(LlmRequest request, CancellationToken cancellationToken = default) → IAsyncEnumerable<LlmChunk>` · `src/Shoggoth.Core/Llm/ILlmClient.cs:10-15`

**02 · B → C** · Вызов · Уточнить модель и профиль\
`MigrateIfNeeded() → TurnSlotLease · profile.Apply(request, lease.Endpoint, SessionReasoningEffort)` · `src/Shoggoth.Core/Slots/MigratingTurnClient.cs:61-82`

**03 · C → D** · Вызов · Дождаться слота\
`AcquireSlotAsync(cancellationToken) · RouteAllows(_serverId) · _inner.StreamAsync(request, cancellationToken)` · `src/Shoggoth.Core/Slots/SlotManager.cs:680-730`

**04 · D → E** · Вызов · Начать попытку\
`RetryingLlmClient → OpenAiLlmClient(endpoint.BaseUrl, attachmentResolver: ResolveAttachment, apiKey: endpoint.ApiKey, gateway: endpoint.GatewayManaged, idleTimeout: …)` · `src/Shoggoth.Host/Program.cs:233-255`

**05 · E → E** · Запись · Собрать тело запроса\
`BuildPayload(LlmRequest request) → JsonObject · stream=true · stream_options.include_usage=true` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:230-291`

**06 · E → E** · Запись · При наличии вложений\
`BuildContentParts(ChatMessage message, bool allowImages) → JsonArray` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:372-403`

**07 · E → E** · Запись · Для шлюза скрыть секреты\
`GatewayRedaction.Scrub(JsonObject payload) · Visit(JsonNode?)` · `src/Shoggoth.Infrastructure/Llm/GatewayRedaction.cs:19-52`

**08 · E → F** · Вызов · Отправить JSON\
`POST {BaseUrl}/chat/completions · HttpCompletionOption.ResponseHeadersRead` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:43-80`

**09 · F → E** · Ответ · Прочитать строки SSE\
`ReadLineAsync(idleCts.Token) → data · [DONE]` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:92-137`

**10 · E → E** · Ответ · Разобрать ответ и вызовы\
`ParseChunks(string json) → IEnumerable<LlmChunk> · choices[0].delta.tool_calls[]` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:492-556`

**11 · E → A** · Событие · По мере чтения вернуть события\
`ContentDelta → TokenEvent · ReasoningDelta → ReasoningEvent · Final → TokenUsageEvent` · `src/Shoggoth.Core/Agents/AgentLoop.cs:102-162`

**12 · E → D** · Особый случай · При обрыве отклонить поток\
`[DONE] ∨ Final.FinishReason ≠ null · LlmStreamTruncatedException` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:132-158`

**13 · D → E** · Особый случай · При сбое до первого фрагмента\
`IsRetryable(exception, cancellationToken) · Task.Delay(…)` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:45-88`

**14 · C → C** · Запись · Завершить учёт аренды\
`Usage.Release(agentId, serverId) · ReportSuccess(serverId) / ReportFailure(serverId)` · `src/Shoggoth.Core/Slots/SlotManager.cs:774-804`

## Связанные тесты

- Скрытие секретов в истории и схемах при сохранении Bearer `tests/Shoggoth.Core.Tests/GatewayClientTests.cs:57-104`
- Несколько вызовов инструментов в одном фрагменте `tests/Shoggoth.Core.Tests/AuditRegressionTests.cs:239-260`
- Сбой в потоке исключает завершение хода и запуск инструмента `tests/Shoggoth.Core.Tests/CoreReviewTests.cs:424-449`

## Методы C# в диапазонах шагов

- 02 · [MigratingTurnClient.StreamAsync · 61-83](../catalog/methods-5.md#method-100)
- 03, 14 · [SlotManager.SlotLeaseLlmClient.StreamAsync · 668-821](../catalog/methods-7.md#method-138)
- 05 · [OpenAiLlmClient.BuildPayload · 230-292](../catalog/methods-5.md#method-103)
- 06 · [OpenAiLlmClient.BuildContentParts · 372-404](../catalog/methods-5.md#method-102)
- 07 · [GatewayRedaction.Scrub · 19-29](../catalog/methods-3.md#method-59)
- 07 · [GatewayRedaction.Visit · 31-53](../catalog/methods-3.md#method-60)
- 08, 09, 12 · [OpenAiLlmClient.StreamAsync · 67-159](../catalog/methods-5.md#method-105)
- 10 · [OpenAiLlmClient.ParseChunks · 445-557](../catalog/methods-5.md#method-104)
- 11 · [AgentLoop.RunAsync · 22-529](../catalog/methods-1.md#method-8)
- 13 · [RetryingLlmClient.IsRetryable · 77-88](../catalog/methods-6.md#method-124)
- 13 · [RetryingLlmClient.StreamAsync · 30-75](../catalog/methods-6.md#method-125)
