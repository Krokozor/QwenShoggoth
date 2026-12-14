# Методы C# · Часть 6

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-105"></a>

## `PlaywrightBrowserHub.GetOrCreateBrowserAsync`

`Shoggoth.Infrastructure.Browser` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:861-906`

```csharp
private async Task<AgentBrowser> GetOrCreateBrowserAsync(AgentId agentId, CancellationToken ct)
```

- [browser · 02](../flows/browser.md)

<a name="method-106"></a>

## `PlaywrightBrowserHub.NavigateAsync`

`Shoggoth.Infrastructure.Browser` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:113-144`

```csharp
public Task<BrowserOutcome<BrowserPageInfo>> NavigateAsync(AgentId agentId, string? url, BrowserNavAction action, CancellationToken cancellationToken = default)
```

- [browser · 03](../flows/browser.md)

<a name="method-107"></a>

## `PlaywrightBrowserHub.RunAsync`

`Shoggoth.Infrastructure.Browser` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:1292-1350`

```csharp
private async Task<BrowserOutcome<T>> RunAsync<T>(AgentId agentId, Func<IPage, Task<T>> action, CancellationToken ct)
```

- [browser · 04](../flows/browser.md)

<a name="method-108"></a>

## `PriorityGate.AcquireAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:86-124`

```csharp
public async Task AcquireAsync(int priority, CancellationToken cancellationToken = default)
```

- [slot · 09](../flows/slot-manager.md)

<a name="method-109"></a>

## `PriorityGate.CompleteNext`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:148-168`

```csharp
private void CompleteNext()
```

- [slot · 14](../flows/slot-manager.md)

<a name="method-110"></a>

## `PriorityGate.Release`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:127-142`

```csharp
public void Release()
```

- [slot · 14](../flows/slot-manager.md)

<a name="method-111"></a>

## `PriorityGate.UpdateRemoteCapacity`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:43-53`

```csharp
internal void UpdateRemoteCapacity(int total, int free)
```

- [discovery · 10](../flows/discovery.md)

<a name="method-112"></a>

## `ProjectContainer.Pause`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectContainer.cs:158-203`

```csharp
public void Pause()
```

- [project · 11](../flows/project.md)

<a name="method-113"></a>

## `ProjectContainer.Resume`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectContainer.cs:209-218`

```csharp
public void Resume(CancellationToken hostToken)
```

- [project · 12](../flows/project.md)

<a name="method-114"></a>

## `ProjectRegistry.LoadAll`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:64-89`

```csharp
public int LoadAll()
```

- [project · 05](../flows/project.md)
- [project · 07](../flows/project.md)

<a name="method-115"></a>

## `ProjectRegistry.SetActive`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:180-203`

```csharp
public bool SetActive(string projectId)
```

- [project · 10](../flows/project.md)

<a name="method-116"></a>

## `ProjectWakeService.ExecuteAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/ProjectWakeService.cs:13-18`

```csharp
protected override Task ExecuteAsync(CancellationToken stoppingToken)
```

- [project · 09](../flows/project.md)

<a name="method-117"></a>

## `RebuildGate.Check`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildGate.cs:17-48`

```csharp
public static GateResult Check(AgentSupervisor supervisor, KanbanService kanban)
```

- [build · 03](../flows/build.md)

<a name="method-118"></a>

## `RebuildService.RebuildAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:65-86`

```csharp
public async Task<RebuildResult> RebuildAsync(CancellationToken cancellationToken = default)
```

- [build · 02](../flows/build.md)

<a name="method-119"></a>

## `RebuildService.RebuildCoreAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:125-203`

```csharp
private async Task<RebuildResult> RebuildCoreAsync(CancellationToken cancellationToken)
```

- [build · 04](../flows/build.md)
- [build · 05](../flows/build.md)
- [build · 07](../flows/build.md)
- [build · 08](../flows/build.md)

<a name="method-120"></a>

## `RebuildService.RunTestGateAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:210-234`

```csharp
private Task<ProcessResult> RunTestGateAsync(CancellationToken cancellationToken, int attempt)
```

- [build · 06](../flows/build.md)

<a name="method-121"></a>

## `RebuildTool.ExecuteAsync`

`Shoggoth.Core.Tools.SelfBuild` · `src/Shoggoth.Core/Tools/SelfBuild/RebuildTool.cs:38-70`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [build · 01](../flows/build.md)
- [build · 09](../flows/build.md)

<a name="method-122"></a>

## `RetryingLlmClient.IsRetryable`

`Shoggoth.Core.Llm` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:77-88`

```csharp
private static bool IsRetryable(Exception exception, CancellationToken cancellationToken)
```

- [retry · 03](../flows/retry-policy.md)
- [inference · 13](../flows/inference.md)

<a name="method-123"></a>

## `RetryingLlmClient.StreamAsync`

`Shoggoth.Core.Llm` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:30-75`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [retry · 03](../flows/retry-policy.md)
- [inference · 13](../flows/inference.md)

<a name="method-124"></a>

## `ReviewService.CheckMergeAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/MergeCheck.cs:87-111`

```csharp
public async Task<MergeCheckResult> CheckMergeAsync(string taskId, IShellService shell, CancellationToken token = default, RepoConfig? displayedRepo = null)
```

- [git · 07](../flows/git.md)

<a name="method-125"></a>

## `ReviewService.CleanupDoneTaskAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/ReviewService.cs:252-269`

```csharp
private async Task CleanupDoneTaskAsync(RepoConfig repo, string taskId, string actor, CancellationToken cancellationToken)
```

- [git · 14](../flows/git.md)

<a name="method-126"></a>

## `ReviewService.MergeCandidateAsync`

`Shoggoth.Core.Review` · `src/Shoggoth.Core/Review/MergeCheck.cs:113-122`

```csharp
private async Task<GitResult> MergeCandidateAsync(string dir, MergeInputs inputs, CancellationToken token)
```

- [git · 07](../flows/git.md)
