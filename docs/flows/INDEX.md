# QwenShoggoth · движение данных

QwenShoggoth `main` · Shoggoth-Connector `b521594`

Сначала выберите сценарий. Его карточка содержит границы, владельца состояния, последовательность вызовов, сигнатуры, строки кода и связанные тесты. Подробности и условия ветвления открываются из карточки.

**Начать с сообщения** · [Чат → агент](flows/agent-turn.md) → [Цикл генерации](flows/agent-loop.md) → [Аренда слота](flows/slot-manager.md) → [Запрос модели](flows/inference.md).

**Разобрать сбой** · [Смена режима повтора внутри хода](details/retry.md) · [Сигнал после перезапуска](details/attention.md) · [Запись истории и восстановление](details/state.md).

[Схемы в браузере](index.html) · [Граф JSON](graph.json) · [Формат и чтение](FORMAT.md) · [Тесты по файлам](TESTS.md) · [Проверки](CHECKS.md)

[Инструкция для Qwen](../../QWEN.md) · [Синхронизация с кодом](SYNC.md) · [Покрытие в PR](COVERAGE.md) · [Ревью ботом](SEMANTIC.md)

Пути в ссылках отсчитываются от открытого файла. В ссылках на код `src/` и `tests/` начинаются в QwenShoggoth. Начальный `@` указывает на корень Shoggoth-Connector.


## Проект и сессия

1. [Запуск и смена проекта](flows/project.md) · `project` · 13 шагов
2. [От сообщения до хода агента](flows/agent-turn.md) · `turn` · 14 шагов
3. [История и восстановление](flows/state.md) · `state` · 13 шагов
4. [От изображения до запроса модели](flows/attachments.md) · `attachments` · 11 шагов

## Ход агента

5. [Генерация и выполнение инструментов](flows/agent-loop.md) · `loop` · 14 шагов
6. [Поручение и возврат отчёта](flows/delegation.md) · `delegation` · 12 шагов
7. [Выбор модели и срок аренды слота](flows/slot-manager.md) · `slot` · 14 шагов
8. [Повтор, отмена и завершение хода](flows/retry-policy.md) · `retry` · 15 шагов
9. [Поток ответа в чате](flows/live.md) · `live` · 13 шагов
10. [Сигналы внимания и восстановление](flows/attention.md) · `attention` · 14 шагов

## Модели и шлюз

11. [Как шлюз обновляет список моделей](flows/discovery.md) · `discovery` · 14 шагов
12. [От запроса агента до ответа модели](flows/inference.md) · `inference` · 14 шагов
13. [Как задание проходит через коннектор](flows/connector.md) · `connector` · 14 шагов

## Совместная работа

14. [Канбан и история карточки](flows/board.md) · `board` · 14 шагов
15. [Вопрос директора и ответ человека](flows/human.md) · `human` · 14 шагов
16. [От назначения задачи до слияния](flows/git.md) · `git` · 14 шагов
17. [Фоновая переработка описания задачи](flows/jobs.md) · `jobs` · 11 шагов

## Инструменты

18. [Внешние инструменты через MCP](flows/mcp.md) · `mcp` · 11 шагов
19. [Браузер агента и ручное управление](flows/browser.md) · `browser` · 11 шагов
20. [Самосборка и смена версии хоста](flows/build.md) · `build` · 11 шагов

## Ход агента

21. [Место агента в очереди](flows/slot-queue.md) · `queue` · 9 шагов

## Интерфейсы C#

[IAgentStore](interfaces/IAgentStore.md) · [IBackgroundJobStore](interfaces/IBackgroundJobStore.md) · [IBackgroundJobType](interfaces/IBackgroundJobType.md) · [IBrowserHub](interfaces/IBrowserHub.md)
[IEventLog](interfaces/IEventLog.md) · [IGitService](interfaces/IGitService.md) · [ILlmClient](interfaces/ILlmClient.md) · [IProcessRunner](interfaces/IProcessRunner.md)
[IProjectStore](interfaces/IProjectStore.md) · [IPtyService](interfaces/IPtyService.md) · [IShellService](interfaces/IShellService.md) · [ITaskBoard](interfaces/ITaskBoard.md)
[ITaskDescriptionStore](interfaces/ITaskDescriptionStore.md) · [ITokenCounter](interfaces/ITokenCounter.md) · [ITool](interfaces/ITool.md) · [IToolRegistry](interfaces/IToolRegistry.md)

## Другие точки входа

- **HTTP и WebSocket**
  - [GET /api/projects … POST /api/agents/{id}/kill](catalog/routes-1.md)
  - [GET /api/agents/{id}/todo … GET /ui/attention](catalog/routes-2.md)
- **Страницы Blazor**
  - [/ … /workspace](catalog/pages-1.md)
- **События агента**
  - [TokenEvent … TokenUsageEvent](catalog/signals-1.md)
- **События журнала**
  - [decision.asked … agent.renamed](catalog/events-1.md)
  - [agent.reparented … browser.close_failed](catalog/events-2.md)
  - [agent.downloads_archived … system.event_error](catalog/events-3.md)
- **Методы C#**
  - [AgentInbox.DrainInbox … AgentSupervisor.PersistHistory](catalog/methods-1.md)
  - [AgentSupervisor.QueueFor … AttentionService.Restore](catalog/methods-2.md)
  - [AttentionService.Snippet … GatewayRedaction.Scrub](catalog/methods-3.md)
  - [GatewayRedaction.Visit … LiveHub.OnActiveChanged](catalog/methods-4.md)
  - [LiveHub.OnAgentEvent … OpenAiLlmClient.ObserveQueueAsync](catalog/methods-5.md)
  - [OpenAiLlmClient.ParseChunks … RebuildService.RebuildCoreAsync](catalog/methods-6.md)
  - [RebuildService.RunTestGateAsync … SlotManager.SlotLeaseLlmClient.AcquireSlotAsync](catalog/methods-7.md)
  - [SlotManager.SlotLeaseLlmClient.StreamAsync … WatchdogLoop.RunAsync](catalog/methods-8.md)

## Проверка актуальности

Запустите `python tools/flows/sync.py check`. Сверьте поведение и проверки в рабочей копии. Ссылки HTML ведут в main и могут расходиться с вашей веткой.

- Krokozor/QwenShoggoth · `main`
- tnag700/Shoggoth-Connector · `b521594cc722b5d97ddb8b57e93c5793f948a4d0`
