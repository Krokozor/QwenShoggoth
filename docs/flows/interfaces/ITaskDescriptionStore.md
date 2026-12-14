# ITaskDescriptionStore · Board

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/12) · QwenShoggoth `main`

Хранит версии описания задачи, в том числе результат фоновой переработки.

Объявление в `src/Shoggoth.Core/Board/ITaskDescriptionStore.cs:8-14`

## Контракт

```csharp
IReadOnlyList<TaskDescriptionVersion> Load()
void Save(TaskDescriptionVersion version)
```

## Прямые реализации

- `JsonTaskDescriptionStore` · `src/Shoggoth.Infrastructure/Storage/JsonTaskDescriptionStore.cs:10`

## Связанные сценарии

- [Фоновая переработка описания задачи](../flows/jobs.md)
