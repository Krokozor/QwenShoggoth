# Методы C# · Часть 7

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-128"></a>

## `RebuildTool.ExecuteAsync`

`Shoggoth.Core.Tools.SelfBuild` · `src/Shoggoth.Core/Tools/SelfBuild/RebuildTool.cs:38-70`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [build · 01](../flows/build.md)
- [build · 09](../flows/build.md)

<a name="method-129"></a>

## `RetryingLlmClient.IsRetryable`

`Shoggoth.Core.Llm` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:77-88`

```csharp
private static bool IsRetryable(Exception exception, CancellationToken cancellationToken)
```

- [retry · 03](../flows/retry-policy.md)
- [inference · 13](../flows/inference.md)

<a name="method-130"></a>

## `RetryingLlmClient.StreamAsync`

`Shoggoth.Core.Llm` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:30-75`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [retry · 03](../flows/retry-policy.md)
- [inference · 13](../flows/inference.md)

<a name="method-131"></a>

## `ReviewService.CheckMergeAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/MergeCheck.cs:87-111`

```csharp
public async Task<MergeCheckResult> CheckMergeAsync(string taskId, IShellService shell, CancellationToken token = default, RepoConfig? displayedRepo = null)
```

- [git · 07](../flows/git.md)

<a name="method-132"></a>

## `ReviewService.CleanupDoneTaskAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:252-269`

```csharp
private async Task CleanupDoneTaskAsync(RepoConfig repo, string taskId, string actor, CancellationToken cancellationToken)
```

- [git · 14](../flows/git.md)

<a name="method-133"></a>

## `ReviewService.MergeCandidateAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/MergeCheck.cs:113-122`

```csharp
private async Task<GitResult> MergeCandidateAsync(string dir, MergeInputs inputs, CancellationToken token)
```

- [git · 07](../flows/git.md)

<a name="method-134"></a>

## `ReviewService.MergeManuallyAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:275-317`

```csharp
public async Task<ReviewResult> MergeManuallyAsync(string taskId, string actor, CancellationToken cancellationToken = default)
```

- [git · 12](../flows/git.md)

<a name="method-135"></a>

## `ReviewService.MergeReservedAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:336-381`

```csharp
private async Task<GitResult> MergeReservedAsync(RepoConfig repo, TaskCard card, string actor, CancellationToken cancellationToken)
```

- [git · 13](../flows/git.md)

<a name="method-136"></a>

## `ReviewService.MergeReviewedAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:197-245`

```csharp
private async Task<ReviewResult> MergeReviewedAsync(RepoConfig repo, TaskCard card, AgentId assignee, string actor, bool manual, CancellationToken cancellationToken)
```

- [git · 10](../flows/git.md)
- [git · 11](../flows/git.md)
- [git · 14](../flows/git.md)

<a name="method-137"></a>

## `ReviewService.RejectAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:110-154`

```csharp
private async Task<ReviewResult> RejectAsync(TaskCard card, string? comments, string actor, CancellationToken cancellationToken)
```

- [git · 09](../flows/git.md)

<a name="method-138"></a>

## `ReviewService.ReviewAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:69-108`

```csharp
public async Task<ReviewResult> ReviewAsync(string taskId, ReviewVerdict verdict, string? comments, string actor, CancellationToken cancellationToken = default, long? expectedRevision = null)
```

- [git · 08](../flows/git.md)

<a name="method-139"></a>

## `SlotManager.AcquireForRouteAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.Gateway.cs:56-66`

```csharp
private Task AcquireForRouteAsync(string serverId, PriorityGate gate, int priority, string? agentId, CancellationToken token)
```

- [queue · 01](../flows/slot-queue.md)

<a name="method-140"></a>

## `SlotManager.AcquireTurnLease`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:375-398`

```csharp
public TurnSlotLease AcquireTurnLease(string? pinnedServerId, int slotPriority, string? agentId = null)
```

- [slot · 04](../flows/slot-manager.md)

<a name="method-141"></a>

## `SlotManager.GatewayWait.Dispose`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotQueue.cs:52-52`

```csharp
public void Dispose()
```

- [queue · 07](../flows/slot-queue.md)

<a name="method-142"></a>

## `SlotManager.GatewayWait.Update`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotQueue.cs:38-50`

```csharp
public void Update(int? position)
```

- [queue · 07](../flows/slot-queue.md)

<a name="method-143"></a>

## `SlotManager.HasFreeSlot`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:341-342`

```csharp
private bool HasFreeSlot(ServerEndpoint endpoint)
```

- [slot · 03](../flows/slot-manager.md)

<a name="method-144"></a>

## `SlotManager.NotifyQueueChanged`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotQueue.cs:32-32`

```csharp
private void NotifyQueueChanged()
```

- [queue · 07](../flows/slot-queue.md)

<a name="method-145"></a>

## `SlotManager.QueueFor`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotQueue.cs:20-30`

```csharp
public SlotWait? QueueFor(string agentId)
```

- [queue · 08](../flows/slot-queue.md)

<a name="method-146"></a>

## `SlotManager.ResolveEndpoint`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:309-334`

```csharp
public ServerEndpoint ResolveEndpoint(string? pinnedServerId)
```

- [slot · 03](../flows/slot-manager.md)

<a name="method-147"></a>

## `SlotManager.SlotLeaseLlmClient.AcquireSlotAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:835-855`

```csharp
private async Task AcquireSlotAsync(CancellationToken cancellationToken)
```

- [slot · 10](../flows/slot-manager.md)

<a name="method-148"></a>

## `SlotManager.SlotLeaseLlmClient.StreamAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.cs:673-829`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [slot · 08](../flows/slot-manager.md)
- [slot · 11](../flows/slot-manager.md)
- [slot · 12](../flows/slot-manager.md)
- [inference · 03](../flows/inference.md)
- [inference · 14](../flows/inference.md)
- [queue · 03](../flows/slot-queue.md)
