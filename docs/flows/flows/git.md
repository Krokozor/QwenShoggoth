# От назначения задачи до слияния · `git`

[Карта](../INDEX.md) · [Схема](../index.html#git) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/git.md) · [JSON 1](../graph/git-1.json) · [JSON 2](../graph/git-2.json)

У задачи и каждого исполнителя свои ветки. Пробная проверка не меняет ветки, а одобрение и ручное слияние работают с реальными коммитами.

- **Владелец состояния** — GitWorkspace управляет рабочими копиями, а KanbanService резервирует карточку для слияния.
- **Вход** — AssignTaskRequest задаёт исполнителя, ReviewService получает ID задачи, вердикт и комментарии.
- **Выход** — После слияния в базовую ветку ReviewService возвращает успешный ReviewResult и переводит TaskCard в Done.
- **Правило** — Перед слиянием в базовую ветку ReviewService проверяет чистоту рабочей копии и совпадение текущей ветки с RepoConfig.BaseBranch.
- **Сбой или отмена** — При сбое слияния в базовую ветку ReviewResult сообщает об ошибке, задача остаётся в Review.

**Интерфейсы**

- [IGitService](../interfaces/IGitService.md)
- [IShellService](../interfaces/IShellService.md)
- [IEventLog](../interfaces/IEventLog.md)
- [IAgentStore](../interfaces/IAgentStore.md)
- [ITaskBoard](../interfaces/ITaskBoard.md)
- [ITool](../interfaces/ITool.md)

**Рядом**

- [Канбан и история карточки](board.md)
- [Поручение и возврат отчёта](delegation.md)
- [Запуск и смена проекта](project.md)

## Участники

- **A** Карточка и API · `TaskDetails.razor · Api`
- **B** Агент · `AgentSupervisor`
- **C** Доска · `KanbanService`
- **D** Ревью · `ReviewService`
- **E** Рабочие копии · `GitWorkspace`
- **F** Репозиторий · `IGitService`
- **G** Коммит · `GitCommitTool`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Назначить исполнителя\
`POST /api/board/{id}/assign · AssignTaskRequest → AssignTask` · `src/Shoggoth.Host/Api.cs:146-186`

**02 · B → E** · Вызов · Зарезервировать сеанс\
`TryBeginTurn() → ResolveRepo(card.Repo) → EnsureWorktreeAsync` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2378-2410`

**03 · E → F** · Вызов · Проверить существующую копию\
`CheckWorktreeAsync(repo, path, branch, token) → GitResult` · `src/Shoggoth.Core/Git/GitWorkspace.cs:91-109`

**04 · E → F** · Запись · Для новой копии создать ветки\
`BaseBranch → task/{projectId}/{taskId} → agents/{projectId}/{taskId}/{agentId}` · `src/Shoggoth.Core/Git/GitWorkspace.cs:122-166`

**05 · B → C** · Запись · Зафиксировать назначение\
`Assign(taskId, id, actor) → TaskCard · SaveState(ToRecord(session))` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2417-2445`

**06 · G → F** · Запись · Зафиксировать правки агента\
`git_commit(message, paths) → CommitAsync(context.WorkDir, message, paths, cancellationToken)` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:153-173`

**07 · A → D** · Вызов · По запросу проверить кандидата\
`CheckMergeAsync(taskId, shell, token, displayedRepo) → MergeCheckResult` · `src/Shoggoth.Core/Review/MergeCheck.cs:86-121`

**08 · A → D** · Вызов · Передать решение по ревью\
`POST /api/board/{id}/review · ReviewAsync(taskId, verdict, comments, actor) → ReviewResult` · `src/Shoggoth.Core/Review/ReviewService.cs:69-107`

**09 · D → C** · Событие · При отказе вернуть в работу\
`ReturnForChanges(card, actor, reason) → ReviewRejected` · `src/Shoggoth.Core/Review/ReviewService.cs:116-153`

**10 · D → E** · Запись · При одобрении слить в задачу\
`MergeAgentIntoTaskAsync(repo, card.Id, assignee.Value, cancellationToken) → GitResult` · `src/Shoggoth.Core/Review/ReviewService.cs:197-212`

**11 · D → A** · Ответ · Если требуется человек\
`MergePolicy.Human → ReviewApprovedAwaitingHuman` · `src/Shoggoth.Core/Review/ReviewService.cs:213-226`

**12 · A → D** · Вызов · При ручном слиянии повторить\
`POST /api/board/{id}/merge → MergeManuallyAsync(taskId, actor)` · `src/Shoggoth.Core/Review/ReviewService.cs:275-315`

**13 · D → F** · Запись · Слить выбранный коммит в базу\
`ReviewMergeStarted · {task, Revision, repo, BaseBranch, sha} → MergeAsync` · `src/Shoggoth.Core/Review/ReviewService.cs:336-381`

**14 · D → C** · Событие · После успеха закрыть задачу\
`approval.Complete → ReviewApproved / ReviewMergedManually → CleanupDoneTaskAsync` · `src/Shoggoth.Core/Review/ReviewService.cs:228-268`

## Связанные тесты

- Повторное создание рабочей копии и старт от настроенной базовой ветки. `tests/Shoggoth.Core.Tests/GitWorkspaceTests.cs:55-81`
- Проверка обеих веток без сдвига ссылок. При конфликте команда не запускается. `tests/Shoggoth.Core.Tests/ReviewServiceTests.cs:168-209`
- Изменения в базовой копии блокируют слияние. Ручное слияние закрывает задачу. `tests/Shoggoth.Core.Tests/ReviewServiceTests.cs:431-454`

## Методы C# в диапазонах шагов

- 01 · [Api.MapShoggothApi · 35-814](../catalog/methods-2.md#method-34)
- 02, 05 · [AgentSupervisor.AssignTask · 2370-2446](../catalog/methods-1.md#method-12)
- 03 · [GitWorkspace.CheckWorktreeAsync · 91-110](../catalog/methods-4.md#method-63)
- 04 · [GitWorkspace.EnsureWorktreeAsync · 116-167](../catalog/methods-4.md#method-64)
- 06 · [GitCommitTool.ExecuteAsync · 153-173](../catalog/methods-4.md#method-62)
- 07 · [ReviewService.CheckMergeAsync · 87-111](../catalog/methods-7.md#method-131)
- 07 · [ReviewService.MergeCandidateAsync · 113-122](../catalog/methods-7.md#method-133)
- 08 · [ReviewService.ReviewAsync · 69-108](../catalog/methods-7.md#method-138)
- 09 · [ReviewService.RejectAsync · 110-154](../catalog/methods-7.md#method-137)
- 10, 11, 14 · [ReviewService.MergeReviewedAsync · 197-245](../catalog/methods-7.md#method-136)
- 12 · [ReviewService.MergeManuallyAsync · 275-317](../catalog/methods-7.md#method-134)
- 13 · [ReviewService.MergeReservedAsync · 336-381](../catalog/methods-7.md#method-135)
- 14 · [ReviewService.CleanupDoneTaskAsync · 252-269](../catalog/methods-7.md#method-132)
