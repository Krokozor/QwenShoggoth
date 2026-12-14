# IBackgroundJobStore · Background

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/1) · QwenShoggoth `main`

Загружает и сохраняет состояние фоновых заданий проекта.

Объявление в `src/Shoggoth.Core/Background/IBackgroundJobStore.cs:7-14`

## Контракт

```csharp
IReadOnlyList<BackgroundJob> Load()
void Save(BackgroundJob job)
void Delete(string jobId)
```

## Прямые реализации

- `JsonBackgroundJobStore` · `src/Shoggoth.Infrastructure/Storage/JsonBackgroundJobStore.cs:10`

## Связанные сценарии

- [Фоновая переработка описания задачи](../flows/jobs.md)
