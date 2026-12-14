# Запуск и смена проекта · `project`

[Карта](../INDEX.md) · [Схема](../index.html#project) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/project.md) · [JSON 1](../graph/project-1.json) · [JSON 2](../graph/project-2.json)

Host создаёт отдельный набор сервисов для каждого проекта. Реестр выбирает один активный проект и управляет его циклом обработки сообщений.

- **Владелец состояния** — ProjectRegistry хранит контейнеры проектов и выбирает активный, а ProjectContainer управляет циклом пробуждения.
- **Вход** — При запуске IProjectStore возвращает список Project, при переключении SetActive принимает идентификатор проекта.
- **Выход** — После смены активного ProjectContainer событие ActiveChanged переключает подписки LiveHub.
- **Правило** — При старте выбран проект с самым поздним LastActiveAt, при равенстве первым идёт наименьший Id.
- **Сбой или отмена** — При неизвестном ID метод SetActive возвращает false и оставляет текущий проект активным.

**Интерфейсы**

- [IProjectStore](../interfaces/IProjectStore.md)
- [IAgentStore](../interfaces/IAgentStore.md)
- [ITaskBoard](../interfaces/ITaskBoard.md)
- [IEventLog](../interfaces/IEventLog.md)
- [IToolRegistry](../interfaces/IToolRegistry.md)

**Рядом**

- [История и восстановление](state.md)
- [От сообщения до хода агента](agent-turn.md)
- [Самосборка и смена версии хоста](build.md)

## Участники

- **A** Хост · `Program · ProjectWakeService`
- **B** Реестр · `ProjectRegistry`
- **C** Метаданные · `IProjectStore`
- **D** Проект · `ProjectContainer`
- **E** Агенты · `AgentSupervisor`
- **F** Обновление UI · `LiveHub`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → A** · Вызов · Загрузить настройки\
`ServerConfigStore.Load · RepoConfigLoader.Load · HostSettingsStore.Load` · `src/Shoggoth.Host/Program.cs:113-166`

**02 · A → B** · Вызов · Собрать реестр\
`new ProjectRegistry(…) · Factory(Project, …) → ProjectContainer` · `src/Shoggoth.Host/Program.cs:582-600`

**03 · A → B** · Вызов · Загрузить все проекты\
`ProfileLoader.Load(…) → projects.LoadAll()` · `src/Shoggoth.Host/Program.cs:713-746`

**04 · B → C** · Вызов · Прочитать каталоги\
`IProjectStore.LoadAll() → IReadOnlyList<Project>` · `src/Shoggoth.Infrastructure/Storage/JsonProjectStore.cs:14-39`

**05 · B → D** · Вызов · Создать по контейнеру\
`_factory(project) → _containers[project.Id]` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:64-78`

**06 · A → D** · Вызов · Связать хранение и сервисы\
`JsonFileStore(projectDir) · FileEventLog · KanbanService · FileAgentStore` · `src/Shoggoth.Host/Program.cs:387-404`

**07 · B → C** · Запись · Зафиксировать выбор\
`LastActiveAt ↓, Id ↑ → PersistStatuses(activeId) → Save(Project)` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:80-87`

**08 · A → E** · Вызов · Восстановить сессии\
`container.Supervisor.RestoreSessions() → int · projects.EnsureDirectors()` · `src/Shoggoth.Host/Program.cs:745-756`

**09 · A → B** · Вызов · Запустить активный цикл\
`ProjectWakeService.ExecuteAsync(CancellationToken) → StartActiveWakeLoop()` · `src/Shoggoth.Host/ProjectWakeService.cs:11-18`

**10 · B → D** · Вызов · При смене приостановить\
`SetActive(string projectId) → bool · Pause()` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:180-200`

**11 · D → E** · Событие · Остановить прежний цикл\
`Supervisor.Pause() · CancellationTokenSource.Cancel()` · `src/Shoggoth.Core/Projects/ProjectContainer.cs:158-202`

**12 · D → E** · Вызов · Возобновить работу\
`Resume(hostToken) → StartWakeLoop(hostToken) · WakePendingAgents()` · `src/Shoggoth.Core/Projects/ProjectContainer.cs:209-218`

**13 · B → F** · Событие · Переподключить экран\
`ActiveChanged → LiveHub.OnActiveChanged() → Attach(Active)` · `src/Shoggoth.Host/LiveHub.cs:86-114`

## Связанные тесты

- Выбор по LastActiveAt `tests/Shoggoth.Core.Tests/ProjectRegistryTests.cs:143-160`
- Пауза и возобновление при смене `tests/Shoggoth.Core.Tests/ProjectRegistryTests.cs:227-245`
- Старые лимиты штатных и пользовательских профилей отключены, исходные файлы сохранены. `tests/Shoggoth.Core.Tests/ProfileLoaderTests.cs:62-81`
- При ошибке в новом лимите загрузчик предупреждает о пропущенном профиле. `tests/Shoggoth.Core.Tests/ProfileLoaderTests.cs:109-126`

## Методы C# в диапазонах шагов

- 04 · [JsonProjectStore.Find · 33-39](../catalog/methods-4.md#method-68)
- 04 · [JsonProjectStore.LoadAll · 25-31](../catalog/methods-4.md#method-69)
- 05, 07 · [ProjectRegistry.LoadAll · 64-89](../catalog/methods-6.md#method-123)
- 09 · [ProjectWakeService.ExecuteAsync · 13-18](../catalog/methods-6.md#method-125)
- 10 · [ProjectRegistry.SetActive · 180-203](../catalog/methods-6.md#method-124)
- 11 · [ProjectContainer.Pause · 158-203](../catalog/methods-6.md#method-121)
- 12 · [ProjectContainer.Resume · 209-218](../catalog/methods-6.md#method-122)
- 13 · [LiveHub.Attach · 103-115](../catalog/methods-4.md#method-81)
- 13 · [LiveHub.OnActiveChanged · 93-101](../catalog/methods-4.md#method-83)
