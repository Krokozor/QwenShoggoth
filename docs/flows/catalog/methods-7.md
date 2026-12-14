# Методы C# · Часть 7

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-128"></a>

## `ReviewService.MergeCandidateAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/MergeCheck.cs:113-122`

```csharp
private async Task<GitResult> MergeCandidateAsync(string dir, MergeInputs inputs, CancellationToken token)
```

- [git · 07](../flows/git.md)

<a name="method-129"></a>

## `ReviewService.MergeManuallyAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:275-317`

```csharp
public async Task<ReviewResult> MergeManuallyAsync(string taskId, string actor, CancellationToken cancellationToken = default)
```

- [git · 12](../flows/git.md)

<a name="method-130"></a>

## `ReviewService.MergeReservedAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:336-381`

```csharp
private async Task<GitResult> MergeReservedAsync(RepoConfig repo, TaskCard card, string actor, CancellationToken cancellationToken)
```

- [git · 13](../flows/git.md)

<a name="method-131"></a>

## `ReviewService.MergeReviewedAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:197-245`

```csharp
private async Task<ReviewResult> MergeReviewedAsync(RepoConfig repo, TaskCard card, AgentId assignee, string actor, bool manual, CancellationToken cancellationToken)
```

- [git · 10](../flows/git.md)
- [git · 11](../flows/git.md)
- [git · 14](../flows/git.md)

<a name="method-132"></a>

## `ReviewService.RejectAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:110-154`

```csharp
private async Task<ReviewResult> RejectAsync(TaskCard card, string? comments, string actor, CancellationToken cancellationToken)
```

- [git · 09](../flows/git.md)

<a name="method-133"></a>

## `ReviewService.ReviewAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:69-108`

```csharp
public async Task<ReviewResult> ReviewAsync(string taskId, ReviewVerdict verdict, string? comments, string actor, CancellationToken cancellationToken = default, long? expectedRevision = null)
```

- [git · 08](../flows/git.md)

<a name="method-134"></a>

## `SlotManager.AcquireTurnLease`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:375-397`

```csharp
public TurnSlotLease AcquireTurnLease(string? pinnedServerId, int slotPriority, string? agentId = null)
```

- [slot · 04](../flows/slot-manager.md)

<a name="method-135"></a>

## `SlotManager.HasFreeSlot`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:341-342`

```csharp
private bool HasFreeSlot(ServerEndpoint endpoint)
```

- [slot · 03](../flows/slot-manager.md)

<a name="method-136"></a>

## `SlotManager.ResolveEndpoint`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:309-334`

```csharp
public ServerEndpoint ResolveEndpoint(string? pinnedServerId)
```

- [slot · 03](../flows/slot-manager.md)

<a name="method-137"></a>

## `SlotManager.SlotLeaseLlmClient.AcquireSlotAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:827-841`

```csharp
private async Task AcquireSlotAsync(CancellationToken cancellationToken)
```

- [slot · 10](../flows/slot-manager.md)

<a name="method-138"></a>

## `SlotManager.SlotLeaseLlmClient.StreamAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:668-821`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [slot · 08](../flows/slot-manager.md)
- [slot · 11](../flows/slot-manager.md)
- [slot · 12](../flows/slot-manager.md)
- [inference · 03](../flows/inference.md)
- [inference · 14](../flows/inference.md)

<a name="method-139"></a>

## `SlotManager.SyncGateway`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.Gateway.cs:69-121`

```csharp
public void SyncGateway(IReadOnlyList<(ServerEndpoint Endpoint, int Free)> snapshot)
```

- [discovery · 09](../flows/discovery.md)

<a name="method-140"></a>

## `SpawnAgentTool.ExecuteAsync`

`Shoggoth.Core.Tools.Management` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:316-364`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [delegation · 01](../flows/delegation.md)

<a name="method-141"></a>

## `TaskDependencies.Evaluate`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/TaskDependencies.cs:28-42`

```csharp
public static IReadOnlyDictionary<string, TaskReadiness> Evaluate(IReadOnlyList<TaskCard> cards)
```

- [board · 12](../flows/board.md)

<a name="method-142"></a>

## `TaskDescriptionService.Add`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/TaskDescriptionService.cs:94-140`

```csharp
public TaskDescriptionVersion Add(string taskId, string text, DescriptionVersionSource source, string? jobId, string actor, string? author = null, long? expectedRevision = null, string? sourceVersionId = null)
```

- [jobs · 09](../flows/jobs.md)

<a name="method-143"></a>

## `TaskHistoryService.ForTask`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/TaskHistoryService.cs:41-59`

```csharp
public IReadOnlyList<TaskHistoryEntry> ForTask(string taskId, int limit = 0)
```

- [board · 13](../flows/board.md)

<a name="method-144"></a>

## `TerminalRouter.RouteTerminal`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/TerminalRouter.cs:37-84`

```csharp
public void RouteTerminal(AgentSession session, TerminalToolCalledEvent called)
```

- [human · 04](../flows/human.md)

<a name="method-145"></a>

## `ToolPolicy.IsTerminalAllowed`

`Shoggoth.Core.Tools` · `src/Shoggoth.Core/Tools/ToolPolicy.cs:39-41`

```csharp
public static bool IsTerminalAllowed(AgentProfile profile, string toolName)
```

- [human · 01](../flows/human.md)

<a name="method-146"></a>

## `WatchdogLoop.RunAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/WatchdogLoop.cs:46-187`

```csharp
public async Task<int> RunAsync(CancellationToken cancellationToken = default)
```

- [build · 11](../flows/build.md)
