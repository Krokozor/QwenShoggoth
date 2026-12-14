# Фоновая переработка описания задачи · `jobs`

[Карта](../INDEX.md) · [Схема](../index.html#jobs) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/jobs.md) · [JSON 1](../graph/jobs-1.json) · [JSON 2](../graph/jobs-2.json)

Карточка сохраняет исходный текст, а результат генерации становится отдельной версией. Если за время ожидания ответа карточка изменилась, новая версия остаётся в истории без смены текущей.

- **Владелец состояния** — BackgroundJobQueue хранит задания проекта, а TaskDescriptionService ведёт версии описания карточки.
- **Вход** — BeautifyRequest передаёт инструкцию, выбранный фрагмент и ID исходной версии для задания kanban-beautify.
- **Выход** — TaskDescriptionVersion получает ID задания и ссылку на исходную версию, а BackgroundJob переходит в Done.
- **Правило** — Если ревизия карточки изменилась во время генерации, новый вариант сохраняется в истории без замены текущего текста.
- **Сбой или отмена** — При достижении MaxAttempts исполнитель сохраняет статус Failed и текст ошибки, а отсутствие сервера попытку не расходует.

**Интерфейсы**

- [IBackgroundJobStore](../interfaces/IBackgroundJobStore.md)
- [IBackgroundJobType](../interfaces/IBackgroundJobType.md)
- [ILlmClient](../interfaces/ILlmClient.md)
- [ITaskDescriptionStore](../interfaces/ITaskDescriptionStore.md)
- [ITaskBoard](../interfaces/ITaskBoard.md)
- [IEventLog](../interfaces/IEventLog.md)

**Рядом**

- [Канбан и история карточки](board.md)
- [Выбор модели и срок аренды слота](slot-manager.md)
- [От запроса агента до ответа модели](inference.md)

## Участники

- **A** Карточка или API · `Kanban / Api`
- **B** Исполнитель · `BackgroundJobRunner`
- **C** Очередь · `BackgroundJobQueue`
- **D** Переработка · `KanbanBeautifyJobType`
- **E** Модель · `ILlmClient`
- **F** Версии карточки · `TaskDescriptionService`
- **G** Выбор сервера · `SlotManager`
- **H** Доска · `KanbanService`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Поставить задание в очередь\
`POST /api/board/{id}/beautify · BeautifyRequest → HTTP 202 {jobId}` · `src/Shoggoth.Host/Api.cs:237-270`

**02 · B → C** · Запись · Сохранить задание\
`Enqueue(type, payloadJson, steps) → BackgroundJob · IBackgroundJobStore.Save(job)` · `src/Shoggoth.Core/Background/BackgroundJobQueue.cs:25-47`

**03 · C → C** · Запись · Восстановить очередь при старте\
`Snapshot · IBackgroundJobStore.Load() · Running → Queued` · `src/Shoggoth.Core/Background/BackgroundJobQueue.cs:145-174`

**04 · B → C** · Вызов · Забрать готовое задание\
`TryDequeue(IsRunnable) → BackgroundJob? · Queued → Running` · `src/Shoggoth.Core/Background/BackgroundJobQueue.cs:49-72`

**05 · B → G** · Вызов · Выбрать разрешённый сервер\
`SlotManager.TryResolveFromAllowed(AllowedEndpoints, BackgroundSlotPriority, actorId) → (endpoint, client)?` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:130-167`

**06 · B → D** · Вызов · Зафиксировать исходную версию\
`BuildPrompt(job, stepIndex, step, previousOutput, options) → string` · `src/Shoggoth.Core/Background/KanbanBeautifyJobType.cs:33-80`

**07 · B → E** · Вызов · Сгенерировать текст шага\
`CompleteAsync(client, model, systemPrompt, prompt, ct) → client.StreamAsync(LlmRequest, ct)` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:205-238`

**08 · D → F** · Запись · Добавить вариант описания\
`ApplyAsync(job, output, endpointId, ct) → Add(taskId, text, source, jobId, actor, author, expectedRevision, sourceVersionId)` · `src/Shoggoth.Core/Background/KanbanBeautifyJobType.cs:83-104`

**09 · F → H** · Запись · Проверить ревизию карточки\
`TaskDescriptionVersion · SetDescription(taskId, text, versionId, actor, expectedRevision) → TaskCard?` · `src/Shoggoth.Core/Board/TaskDescriptionService.cs:94-139`

**10 · B → C** · Событие · Отметить завершение\
`JobStepDone → ApplyAsync(…) → Complete(job.Id) → JobDone` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:166-179`

**11 · B → C** · Особый случай · При сбое повторить или завершить\
`Requeue(jobId, countAttempt, cooldown, error) | Fail(jobId, error, attempts)` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:181-202`

## Связанные тесты

- Восстановление незавершённых заданий после перезапуска `tests/Shoggoth.Core.Tests/BackgroundJobTests.cs:71-84`
- Предел попыток и ожидание доступного сервера `tests/Shoggoth.Core.Tests/BackgroundJobTests.cs:181-229`
- Устаревший ответ сохраняется рядом с ручной правкой `tests/Shoggoth.Core.Tests/CoreReviewTests.cs:538-560`

## Методы C# в диапазонах шагов

- 01 · [Api.MapShoggothApi · 35-814](../catalog/methods-2.md#method-34)
- 02 · [BackgroundJobQueue.Enqueue · 26-47](../catalog/methods-3.md#method-39)
- 04 · [BackgroundJobQueue.TryDequeue · 53-72](../catalog/methods-3.md#method-40)
- 05 · [BackgroundJobRunner.IsRunnable · 130-138](../catalog/methods-3.md#method-42)
- 05, 10, 11 · [BackgroundJobRunner.ProcessJobAsync · 140-203](../catalog/methods-3.md#method-43)
- 06 · [KanbanBeautifyJobType.BuildPrompt · 33-81](../catalog/methods-4.md#method-71)
- 07 · [BackgroundJobRunner.CompleteAsync · 205-238](../catalog/methods-3.md#method-41)
- 08 · [KanbanBeautifyJobType.ApplyAsync · 83-105](../catalog/methods-4.md#method-70)
- 09 · [TaskDescriptionService.Add · 94-140](../catalog/methods-8.md#method-152)
