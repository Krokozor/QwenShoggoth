# IEventLog · Storage

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/4) · QwenShoggoth `main`

Принимает DomainEvent и возвращает записи журнала проекта. Восстановление сигналов внимания использует эти события.

Объявление в `src/Shoggoth.Core/Storage/IStores.cs:20-25`

## Контракт

```csharp
void Append(DomainEvent ev)
IReadOnlyList<DomainEvent> Read()
```

## Прямые реализации

- `FileEventLog` · `src/Shoggoth.Infrastructure/Storage/FileEventLog.cs:13`

## Связанные сценарии

- [Запуск и смена проекта](../flows/project.md)
- [От сообщения до хода агента](../flows/agent-turn.md)
- [История и восстановление](../flows/state.md)
- [Поручение и возврат отчёта](../flows/delegation.md)
- [Выбор модели и срок аренды слота](../flows/slot-manager.md)
- [Повтор, отмена и завершение хода](../flows/retry-policy.md)
- [Сигналы внимания и восстановление](../flows/attention.md)
- [Канбан и история карточки](../flows/board.md)
- [Вопрос директора и ответ человека](../flows/human.md)
- [От назначения задачи до слияния](../flows/git.md)
- [Фоновая переработка описания задачи](../flows/jobs.md)
