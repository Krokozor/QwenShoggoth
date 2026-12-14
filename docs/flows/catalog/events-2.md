# События журнала · Часть 2

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/events) · QwenShoggoth `main`

Имена событий DomainEventTypes для events.jsonl. Поля оболочки — Seq, Timestamp, Type, PayloadJson и Actor. Показаны прямые упоминания констант в src, включая запись и чтение. Наличие константы не гарантирует, что событие возникает в каждом сценарии.

## `agent.reparented`

`AgentReparented` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:50-50`

- AgentSupervisor.cs · 985 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:985`

## `agent.lock_toggled`

`AgentLockToggled` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:51-51`

- AgentSupervisor.cs · 931 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:931`

## `agent.prompt_overridden`

`AgentPromptOverridden` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:52-52`

- AgentSupervisor.cs · 1076 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1076`

## `workflow.applied`

`WorkflowApplied` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:53-53`


## `agent.wake_failed`

`AgentWakeFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:60-60`

- AgentSupervisor.cs · 1352 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1352`

## `review.merge_started`

`ReviewMergeStarted` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:63-63`

- ReviewService.cs · 374 · `src/Shoggoth.Core/Review/ReviewService.cs:374`

## `review.approved`

`ReviewApproved` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:64-64`

- TaskHistoryService.cs · 163 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:163`
- ReviewService.cs · 175 · `src/Shoggoth.Core/Review/ReviewService.cs:175`
- ReviewService.cs · 238 · `src/Shoggoth.Core/Review/ReviewService.cs:238`

## `review.regression_checked`

`RegressionChecked` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:65-65`

- RegressionCheck.cs · 33 · `src/Shoggoth.Core/Review/RegressionCheck.cs:33`
- RegressionCheck.cs · 82 · `src/Shoggoth.Core/Review/RegressionCheck.cs:82`

## `review.merge_checked`

`MergeChecked` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:66-66`

- MergeCheck.cs · 71 · `src/Shoggoth.Core/Review/MergeCheck.cs:71`
- MergeCheck.cs · 101 · `src/Shoggoth.Core/Review/MergeCheck.cs:101`

## `review.rejected`

`ReviewRejected` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:67-67`

- TaskHistoryService.cs · 124 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:124`
- TaskHistoryService.cs · 164 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:164`
- ReviewService.cs · 122 · `src/Shoggoth.Core/Review/ReviewService.cs:122`

## `review.merged_manually`

`ReviewMergedManually` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:68-68`

- TaskHistoryService.cs · 165 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:165`
- ReviewService.cs · 238 · `src/Shoggoth.Core/Review/ReviewService.cs:238`

## `review.approved_awaiting_human`

`ReviewApprovedAwaitingHuman` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:69-69`

- TaskHistoryService.cs · 166 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:166`
- ReviewService.cs · 218 · `src/Shoggoth.Core/Review/ReviewService.cs:218`
- AttentionCase.cs · 122 · `src/Shoggoth.Host/AttentionCase.cs:122`
- TaskAttention.cs · 32 · `src/Shoggoth.Host/TaskAttention.cs:32`
- TaskAttention.cs · 122 · `src/Shoggoth.Host/TaskAttention.cs:122`

## `review.rejected_assignee_gone`

`ReviewRejectedAssigneeGone` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:70-70`

- TaskHistoryService.cs · 167 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:167`
- ReviewService.cs · 142 · `src/Shoggoth.Core/Review/ReviewService.cs:142`

## `message.enqueued`

`MessageEnqueued` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:73-73`

- AgentInbox.cs · 128 · `src/Shoggoth.Core/Runtime/AgentInbox.cs:128`

## `slot.fallback`

`SlotFallback` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:76-76`

- AgentSupervisor.cs · 2786 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2786`

## `context.compacted`

`ContextCompacted` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:79-79`

- AgentCompactionCoordinator.cs · 348 · `src/Shoggoth.Core/Runtime/AgentCompactionCoordinator.cs:348`

## `worktree.cleanup_skipped`

`WorktreeCleanupSkipped` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:82-82`

- AgentSupervisor.cs · 801 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:801`
- AgentSupervisor.cs · 1232 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1232`

## `worktree.ready`

`WorktreeReady` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:83-83`

- AgentSupervisor.cs · 2398 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2398`

## `worktree.failed`

`WorktreeFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:84-84`

- AgentSupervisor.cs · 2398 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2398`

## `worktree.removed`

`WorktreeRemoved` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:85-85`

- AgentSupervisor.cs · 1257 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1257`

## `worktree.remove_failed`

`WorktreeRemoveFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:86-86`

- AgentSupervisor.cs · 1258 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1258`

## `job.queued`

`JobQueued` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:89-89`

- BackgroundJobRunner.cs · 65 · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:65`

## `job.started`

`JobStarted` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:90-90`

- BackgroundJobRunner.cs · 167 · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:167`

## `job.step_done`

`JobStepDone` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:91-91`

- BackgroundJobRunner.cs · 174 · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:174`

## `job.done`

`JobDone` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:92-92`

- BackgroundJobRunner.cs · 179 · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:179`

## `job.failed`

`JobFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:93-93`

- BackgroundJobRunner.cs · 146 · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:146`
- BackgroundJobRunner.cs · 192 · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:192`

## `todo.updated`

`TodoUpdated` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:96-96`

- TodoService.cs · 207 · `src/Shoggoth.Core/Todo/TodoService.cs:207`

## `browser.spawned`

`BrowserSpawned` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:100-100`

- Program.cs · 773 · `src/Shoggoth.Host/Program.cs:773`

## `browser.closed`

`BrowserClosed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:103-103`

- Program.cs · 774 · `src/Shoggoth.Host/Program.cs:774`

## `browser.navigated`

`BrowserNavigated` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:106-106`

- Program.cs · 775 · `src/Shoggoth.Host/Program.cs:775`

## `browser.close_failed`

`BrowserCloseFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:109-109`

- AgentSupervisor.cs · 840 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:840`
