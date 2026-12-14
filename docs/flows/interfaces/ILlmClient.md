# ILlmClient · Llm

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/6) · QwenShoggoth `main`

Принимает LlmRequest и CancellationToken. Компонент, который читает поток LlmChunk, должен учитывать сбой во время перечисления.

Объявление в `src/Shoggoth.Core/Llm/ILlmClient.cs:10-15`

## Контракт

```csharp
IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `RetryingLlmClient` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:11`
- `MigratingTurnClient` · `src/Shoggoth.Core/Slots/MigratingTurnClient.cs:25`
- `SlotLeaseLlmClient` · `src/Shoggoth.Core/Slots/SlotManager.cs:621`
- `ScriptedLlmClient` · `src/Shoggoth.Core/Testing/ScriptedLlmClient.cs:13`
- `OpenAiLlmClient` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:16`

## Связанные сценарии

- [От сообщения до хода агента](../flows/agent-turn.md)
- [От изображения до запроса модели](../flows/attachments.md)
- [Генерация и выполнение инструментов](../flows/agent-loop.md)
- [Выбор модели и срок аренды слота](../flows/slot-manager.md)
- [Повтор, отмена и завершение хода](../flows/retry-policy.md)
- [От запроса агента до ответа модели](../flows/inference.md)
- [Фоновая переработка описания задачи](../flows/jobs.md)
- [Место агента в очереди](../flows/slot-queue.md)
