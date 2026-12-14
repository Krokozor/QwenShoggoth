# Канбан и история карточки · `board`

[Карта](../INDEX.md) · [Схема](../index.html#board) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/board.md) · [JSON 1](../graph/board-1.json) · [JSON 2](../graph/board-2.json)

Человек и агент меняют одну доску проекта. При запуске карточки загружаются из снимка, а журнал нужен для истории и восстановления счётчика номеров.

- **Владелец состояния** — KanbanService управляет карточками проекта и сохраняет их через ITaskBoard.
- **Вход** — CreateTaskRequest задаёт новую задачу, MoveTaskRequest передаёт статус и причину перехода.
- **Выход** — Обновлённая TaskCard сохраняется в board/tasks.json, а событие TaskStatusChanged попадает в IEventLog.
- **Правило** — При смене статуса через Move карточка переходит в Done только из Review. Из Done задачу можно вернуть на доработку (issue #50).
- **Сбой или отмена** — API перемещения возвращает HTTP 400 при недопустимом переходе и HTTP 404 при отсутствии карточки.

**Интерфейсы**

- [ITaskBoard](../interfaces/ITaskBoard.md)
- [IEventLog](../interfaces/IEventLog.md)
- [ITool](../interfaces/ITool.md)

**Рядом**

- [От назначения задачи до слияния](git.md)
- [Фоновая переработка описания задачи](jobs.md)
- [Сигналы внимания и восстановление](attention.md)

## Участники

- **A** Интерфейс и API · `Kanban.razor · Api`
- **B** Инструменты · `ManagementTools`
- **C** Доска · `KanbanService`
- **D** Карточки · `JsonTaskBoard`
- **E** События · `FileEventLog`
- **F** История · `TaskHistoryService`
- **G** Зависимости · `TaskDependencies`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · D → C** · Ответ · При старте прочитать снимок\
`ITaskBoard.Load() → IReadOnlyList<TaskCard>` · `src/Shoggoth.Infrastructure/Storage/JsonTaskBoard.cs:18-35`

**02 · E → C** · Ответ · Уточнить последний номер\
`IEventLog.Read() → IReadOnlyList<DomainEvent>` · `src/Shoggoth.Core/Board/KanbanService.cs:71-96`

**03 · A → C** · Вызов · Создать из формы или API\
`POST /api/board · CreateTaskRequest → 201 TaskCard` · `src/Shoggoth.Host/Api.cs:98-118`

**04 · B → C** · Вызов · Создать по вызову агента\
`create_task(title, description, priority, depends_on) → Task<string>` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:51-76`

**05 · C → C** · Вызов · Проверить и создать карточку\
`Create(title, actor, …) → TaskCard · TaskDependencies.Validate` · `src/Shoggoth.Core/Board/KanbanService.cs:114-141`

**06 · A → C** · Вызов · Перенести карточку\
`DropCard(TaskStatus) → Board.Move(id, status, "human")` · `src/Shoggoth.Host/Components/Pages/Kanban.razor:385-413`

**07 · B → C** · Вызов · Изменить статус из инструмента\
`move_task(task_id, status, reason) → Task<string>` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:149-177`

**08 · C → C** · Вызов · Проверить границу Done\
`IsTransitionAllowed(TaskStatus from, TaskStatus to) → bool` · `src/Shoggoth.Core/Board/KanbanService.cs:397-406`

**09 · C → A** · Особый случай · При отказе вернуть ошибку\
`POST /api/board/{id}/move · MoveTaskRequest → 400 / 404` · `src/Shoggoth.Host/Api.cs:120-143`

**10 · C → D** · Запись · Сохранить текущий снимок\
`Save(TaskCard) → board/tasks.json` · `src/Shoggoth.Infrastructure/Storage/JsonTaskBoard.cs:38-55`

**11 · C → E** · Событие · Записать переход и причину\
`TaskStatusChanged · {task, from, to, reason} + Actor` · `src/Shoggoth.Core/Board/KanbanService.cs:169-211`

**12 · A → G** · Вызов · Отобрать готовые задачи\
`TaskDependencies.Evaluate(cards) → IReadOnlyDictionary<string, TaskReadiness>` · `src/Shoggoth.Core/Board/TaskDependencies.cs:28-42`

**13 · E → F** · Ответ · Отобрать события по ID\
`ForTask(string taskId, int limit) → IReadOnlyList<TaskHistoryEntry>` · `src/Shoggoth.Core/Board/TaskHistoryService.cs:41-59`

**14 · F → A** · Ответ · Показать журнал карточки\
`LoadJournal(cardId) · Entries, Total, JournalPreviewCount` · `src/Shoggoth.Host/Components/Pages/Kanban.razor:454-470`

## Связанные тесты

- Done не терминален: возврат на доработку и вход только из Review. `tests/Shoggoth.Core.Tests/Wave2RegressionTests.cs:298-321`
- Фильтр готовности, неизвестная зависимость и цикл. `tests/Shoggoth.Core.Tests/TaskDependenciesTests.cs:12-46`
- Причина переноса в записи журнала. `tests/Shoggoth.Core.Tests/KanbanServiceTests.cs:64-78`

## Методы C# в диапазонах шагов

- 01 · [JsonTaskBoard.Load · 26-36](../catalog/methods-4.md#method-68)
- 03, 09 · [Api.MapShoggothApi · 34-810](../catalog/methods-2.md#method-33)
- 04 · [CreateTaskTool.ExecuteAsync · 60-76](../catalog/methods-3.md#method-45)
- 05 · [KanbanService.Create · 104-156](../catalog/methods-4.md#method-75)
- 07 · [MoveTaskTool.ExecuteAsync · 157-177](../catalog/methods-5.md#method-100)
- 08 · [KanbanService.IsTransitionAllowed · 397-406](../catalog/methods-4.md#method-76)
- 10 · [JsonTaskBoard.Save · 38-55](../catalog/methods-4.md#method-69)
- 11 · [KanbanService.MoveCore · 169-212](../catalog/methods-4.md#method-77)
- 12 · [TaskDependencies.Evaluate · 28-42](../catalog/methods-7.md#method-140)
- 13 · [TaskHistoryService.ForTask · 41-59](../catalog/methods-7.md#method-142)
