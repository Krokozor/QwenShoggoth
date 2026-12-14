# IBackgroundJobType · Background

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/2) · QwenShoggoth `main`

Описывает тип фоновой работы и способ исполнения задания.

Объявление в `src/Shoggoth.Core/Background/IBackgroundJobType.cs:8-42`

## Контракт

```csharp
string Id { get; }
string DisplayName { get; }
string BuildPrompt(BackgroundJob job, int stepIndex, BackgroundJobStep step, string previousOutput, BackgroundJobTypeOptions options)
Task ApplyAsync(BackgroundJob job, string output, string? endpointId = null, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `KanbanBeautifyJobType` · `src/Shoggoth.Core/Background/KanbanBeautifyJobType.cs:16`
- `ProjectNameJobType` · `src/Shoggoth.Core/Background/ProjectNameJobType.cs:18`

## Связанные сценарии

- [Фоновая переработка описания задачи](../flows/jobs.md)
