# ITaskBoard · Storage

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/11) · QwenShoggoth `main`

Загружает и сохраняет карточки проекта. Правила смены статуса проверяет KanbanService.

Объявление в `src/Shoggoth.Core/Storage/IStores.cs:10-17`

## Контракт

```csharp
IReadOnlyList<TaskCard> Load()
void Save(TaskCard card)
void Delete(string taskId)
```

## Прямые реализации

- `JsonTaskBoard` · `src/Shoggoth.Infrastructure/Storage/JsonTaskBoard.cs:16`

## Связанные сценарии

- [Запуск и смена проекта](../flows/project.md)
- [Поручение и возврат отчёта](../flows/delegation.md)
- [Канбан и история карточки](../flows/board.md)
- [От назначения задачи до слияния](../flows/git.md)
- [Фоновая переработка описания задачи](../flows/jobs.md)
