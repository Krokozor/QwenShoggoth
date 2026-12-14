# ITokenCounter · Llm

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/13) · QwenShoggoth `main`

Запрашивает точное число токенов у сервера. При null вызывающий код использует локальную оценку. Проверка возможности подсчёта находится в `src/Shoggoth.Core/Runtime/AgentCompactionCoordinator.cs`.

Объявление в `src/Shoggoth.Core/Llm/ITokenCounter.cs:10-18`

## Контракт

```csharp
Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `RetryingLlmClient` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:11`
- `SlotLeaseLlmClient` · `src/Shoggoth.Core/Slots/SlotManager.cs:619`
- `ScriptedLlmClient` · `src/Shoggoth.Core/Testing/ScriptedLlmClient.cs:13`
- `OpenAiLlmClient` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:16`

## Связанные сценарии

Отдельного сценария для этого контракта в срезе нет.
Общий контекст — [Генерация и выполнение инструментов](../flows/agent-loop.md).
