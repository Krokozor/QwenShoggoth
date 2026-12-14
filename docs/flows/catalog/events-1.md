# События журнала · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/events) · QwenShoggoth `main`

Имена событий DomainEventTypes для events.jsonl. Поля оболочки — Seq, Timestamp, Type, PayloadJson и Actor. Показаны прямые упоминания констант в src, включая запись и чтение. Наличие константы не гарантирует, что событие возникает в каждом сценарии.

## `decision.asked`

`DecisionAsked` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:10-10`

- HumanDecisions.cs · 34 · `src/Shoggoth.Core/Board/HumanDecisions.cs:34`
- HumanDecisions.cs · 116 · `src/Shoggoth.Core/Board/HumanDecisions.cs:116`
- AttentionService.cs · 89 · `src/Shoggoth.Core/Events/AttentionService.cs:89`

## `decision.answered`

`DecisionAnswered` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:11-11`

- HumanDecisions.cs · 43 · `src/Shoggoth.Core/Board/HumanDecisions.cs:43`
- HumanDecisions.cs · 143 · `src/Shoggoth.Core/Board/HumanDecisions.cs:143`

## `task.created`

`TaskCreated` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:14-14`

- KanbanService.cs · 145 · `src/Shoggoth.Core/Board/KanbanService.cs:145`
- TaskHistoryService.cs · 155 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:155`
- AttentionCase.cs · 120 · `src/Shoggoth.Host/AttentionCase.cs:120`
- TaskTimeline.razor · 52 · `src/Shoggoth.Host/Components/TaskTimeline.razor:52`
- TaskAttention.cs · 30 · `src/Shoggoth.Host/TaskAttention.cs:30`
- TaskAttention.cs · 104 · `src/Shoggoth.Host/TaskAttention.cs:104`

## `task.status_changed`

`TaskStatusChanged` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:15-15`

- KanbanService.cs · 195 · `src/Shoggoth.Core/Board/KanbanService.cs:195`
- TaskHistoryService.cs · 156 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:156`
- AttentionCase.cs · 121 · `src/Shoggoth.Host/AttentionCase.cs:121`
- TaskTimeline.razor · 53 · `src/Shoggoth.Host/Components/TaskTimeline.razor:53`
- TaskAttention.cs · 31 · `src/Shoggoth.Host/TaskAttention.cs:31`
- TaskAttention.cs · 114 · `src/Shoggoth.Host/TaskAttention.cs:114`

## `task.assigned`

`TaskAssigned` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:16-16`

- KanbanService.cs · 249 · `src/Shoggoth.Core/Board/KanbanService.cs:249`
- TaskHistoryService.cs · 157 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:157`
- AttentionCase.cs · 121 · `src/Shoggoth.Host/AttentionCase.cs:121`
- TaskTimeline.razor · 54 · `src/Shoggoth.Host/Components/TaskTimeline.razor:54`
- TaskAttention.cs · 31 · `src/Shoggoth.Host/TaskAttention.cs:31`
- TaskAttention.cs · 118 · `src/Shoggoth.Host/TaskAttention.cs:118`

## `task.updated`

`TaskUpdated` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:17-17`

- KanbanService.cs · 313 · `src/Shoggoth.Core/Board/KanbanService.cs:313`
- KanbanService.cs · 349 · `src/Shoggoth.Core/Board/KanbanService.cs:349`
- TaskHistoryService.cs · 158 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:158`
- AttentionCase.cs · 120 · `src/Shoggoth.Host/AttentionCase.cs:120`
- TaskTimeline.razor · 56 · `src/Shoggoth.Host/Components/TaskTimeline.razor:56`
- TaskAttention.cs · 33 · `src/Shoggoth.Host/TaskAttention.cs:33`
- TaskAttention.cs · 107 · `src/Shoggoth.Host/TaskAttention.cs:107`

## `task.deleted`

`TaskDeleted` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:18-18`

- KanbanService.cs · 377 · `src/Shoggoth.Core/Board/KanbanService.cs:377`
- TaskHistoryService.cs · 159 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:159`
- TaskTimeline.razor · 55 · `src/Shoggoth.Host/Components/TaskTimeline.razor:55`

## `task.description_versioned`

`TaskDescriptionVersioned` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:19-19`

- TaskDescriptionService.cs · 206 · `src/Shoggoth.Core/Board/TaskDescriptionService.cs:206`
- TaskHistoryService.cs · 160 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:160`
- AttentionCase.cs · 121 · `src/Shoggoth.Host/AttentionCase.cs:121`
- TaskAttention.cs · 33 · `src/Shoggoth.Host/TaskAttention.cs:33`
- TaskAttention.cs · 119 · `src/Shoggoth.Host/TaskAttention.cs:119`

## `task.description_version_hidden`

`TaskDescriptionVersionHidden` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:20-20`

- TaskDescriptionService.cs · 174 · `src/Shoggoth.Core/Board/TaskDescriptionService.cs:174`
- TaskHistoryService.cs · 161 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:161`

## `task.cleanup_failed`

`TaskCleanupFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:21-21`

- TaskHistoryService.cs · 162 · `src/Shoggoth.Core/Board/TaskHistoryService.cs:162`
- ReviewService.cs · 263 · `src/Shoggoth.Core/Review/ReviewService.cs:263`

## `agent.spawned`

`AgentSpawned` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:27-27`

- AgentSupervisor.cs · 703 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:703`

## `agent.killed`

`AgentKilled` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:28-28`

- AgentSupervisor.cs · 821 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:821`

## `agent.restore_skipped`

`AgentRestoreSkipped` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:29-29`

- AgentSupervisor.cs · 2514 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2514`

## `agent.server_pinned`

`AgentServerPinned` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:30-30`

- AgentSupervisor.cs · 2860 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2860`

## `agent.workdir_set`

`AgentWorkDirSet` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:31-31`

- AgentSupervisor.cs · 2939 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2939`

## `agent.final_answer_target`

`AgentFinalAnswerTarget` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:32-32`

- AgentSupervisor.cs · 2967 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2967`

## `agent.final_report`

`AgentFinalReport` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:37-37`

- AttentionService.cs · 74 · `src/Shoggoth.Core/Events/AttentionService.cs:74`
- AgentSupervisor.cs · 1949 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1949`

## `agent.reattached`

`AgentReattached` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:38-38`

- AgentSupervisor.cs · 1190 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1190`

## `agent.sent_message`

`AgentSentMessage` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:39-39`

- TerminalRouter.cs · 78 · `src/Shoggoth.Core/Runtime/TerminalRouter.cs:78`

## `agent.turn_failed`

`AgentTurnFailed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:46-46`

- AttentionService.cs · 101 · `src/Shoggoth.Core/Events/AttentionService.cs:101`
- AgentSupervisor.cs · 2086 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2086`
- AttentionCase.cs · 122 · `src/Shoggoth.Host/AttentionCase.cs:122`
- TaskAttention.cs · 32 · `src/Shoggoth.Host/TaskAttention.cs:32`
- TaskAttention.cs · 125 · `src/Shoggoth.Host/TaskAttention.cs:125`

## `agent.renamed`

`AgentRenamed` · `src/Shoggoth.Core/Events/DomainEventTypes.cs:49-49`

- AgentSupervisor.cs · 902 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:902`
