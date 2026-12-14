# IProjectStore · Projects

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/8) · QwenShoggoth `main`

Загружает проекты и сохраняет их метаданные. Активный контейнер выбирает ProjectRegistry.

Объявление в `src/Shoggoth.Core/Projects/IProjectStore.cs:9-24`

## Контракт

```csharp
IReadOnlyList<Project> LoadAll()
Project? Find(string projectId)
void Save(Project project)
bool Delete(string projectId)
```

## Прямые реализации

- `JsonProjectStore` · `src/Shoggoth.Infrastructure/Storage/JsonProjectStore.cs:14`

## Связанные сценарии

- [Запуск и смена проекта](../flows/project.md)
