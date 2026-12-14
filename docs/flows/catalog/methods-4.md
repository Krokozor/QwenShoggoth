# Методы C# · Часть 4

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-61"></a>

## `GitCommitTool.ExecuteAsync`

`Shoggoth.Core.Tools.Git` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:153-173`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [git · 06](../flows/git.md)

<a name="method-62"></a>

## `GitWorkspace.CheckWorktreeAsync`

`Shoggoth.Core.Git` · `src/Shoggoth.Core/Git/GitWorkspace.cs:91-110`

```csharp
private async Task<GitResult> CheckWorktreeAsync(RepoConfig repo, string path, string branch, CancellationToken token)
```

- [git · 03](../flows/git.md)

<a name="method-63"></a>

## `GitWorkspace.EnsureWorktreeAsync`

`Shoggoth.Core.Git` · `src/Shoggoth.Core/Git/GitWorkspace.cs:116-167`

```csharp
public async Task<GitResult> EnsureWorktreeAsync(RepoConfig repo, string taskId, string agentId, CancellationToken cancellationToken = default)
```

- [git · 04](../flows/git.md)

<a name="method-64"></a>

## `HostRuntimeOptions.ApplyRetryPolicy`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/HostRuntimeOptions.cs:86-96`

```csharp
public void ApplyRetryPolicy(string mode, int maxAttempts, int backoffBaseMs, int backoffMaxMs, int persistentMaxMinutes)
```

- [retry · 15](../flows/retry-policy.md)

<a name="method-65"></a>

## `HostRuntimeOptions.SnapshotRetryPolicy`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/HostRuntimeOptions.cs:72-83`

```csharp
public RetryPolicySnapshot SnapshotRetryPolicy()
```

- [retry · 15](../flows/retry-policy.md)

<a name="method-66"></a>

## `InMemoryToolRegistry.ExecuteAsync`

`Shoggoth.Core.Tools` · `src/Shoggoth.Core/Tools/IToolRegistry.cs:153-177`

```csharp
public async Task<string> ExecuteAsync(string name, string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [loop · 11](../flows/agent-loop.md)

<a name="method-67"></a>

## `JsonProjectStore.Find`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/JsonProjectStore.cs:33-39`

```csharp
public Project? Find(string projectId)
```

- [project · 04](../flows/project.md)

<a name="method-68"></a>

## `JsonProjectStore.LoadAll`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/JsonProjectStore.cs:25-31`

```csharp
public IReadOnlyList<Project> LoadAll()
```

- [project · 04](../flows/project.md)

<a name="method-69"></a>

## `JsonTaskBoard.Load`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/JsonTaskBoard.cs:26-36`

```csharp
public IReadOnlyList<TaskCard> Load()
```

- [board · 01](../flows/board.md)

<a name="method-70"></a>

## `JsonTaskBoard.Save`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/JsonTaskBoard.cs:38-55`

```csharp
public void Save(TaskCard card)
```

- [board · 10](../flows/board.md)

<a name="method-71"></a>

## `KanbanBeautifyJobType.ApplyAsync`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/KanbanBeautifyJobType.cs:83-105`

```csharp
public Task ApplyAsync(BackgroundJob job, string output, string? endpointId = null, CancellationToken cancellationToken = default)
```

- [jobs · 08](../flows/jobs.md)

<a name="method-72"></a>

## `KanbanBeautifyJobType.BuildPrompt`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/KanbanBeautifyJobType.cs:33-81`

```csharp
public string BuildPrompt(BackgroundJob job, int stepIndex, BackgroundJobStep step, string previousOutput, BackgroundJobTypeOptions options)
```

- [jobs · 06](../flows/jobs.md)

<a name="method-73"></a>

## `KanbanService.AnswerDecision`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/HumanDecisions.cs:127-137`

```csharp
internal bool AnswerDecision(Guid id, Action<HumanDecision> deliver)
```

- [human · 09](../flows/human.md)
- [human · 11](../flows/human.md)

<a name="method-74"></a>

## `KanbanService.AskHuman`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/HumanDecisions.cs:106-123`

```csharp
internal void AskHuman(AgentId agent, string json)
```

- [attention · 04](../flows/attention.md)
- [human · 05](../flows/human.md)

<a name="method-75"></a>

## `KanbanService.ConfirmDecision`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/HumanDecisions.cs:139-144`

```csharp
internal void ConfirmDecision(Guid id)
```

- [human · 11](../flows/human.md)

<a name="method-76"></a>

## `KanbanService.Create`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/KanbanService.cs:104-156`

```csharp
public TaskCard Create(string title, string actor = Actors.Human, string description = "", string? repo = null, int priority = 0, string acceptanceCriteria = "", MergePolicy mergePolicy = MergePolicy.Director, IReadOnlyList<string>? dependencies = null)
```

- [board · 05](../flows/board.md)

<a name="method-77"></a>

## `KanbanService.IsTransitionAllowed`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/KanbanService.cs:397-406`

```csharp
public static bool IsTransitionAllowed(TaskStatus from, TaskStatus to)
```

- [board · 08](../flows/board.md)

<a name="method-78"></a>

## `KanbanService.MoveCore`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/KanbanService.cs:169-212`

```csharp
private TaskCard? MoveCore(string taskId, TaskStatus status, string actor, string? reason, MergeReservation? owner, long? expectedRevision = null)
```

- [board · 11](../flows/board.md)

<a name="method-79"></a>

## `LiveHub.AppendStream`

`Shoggoth.Host` · `src/Shoggoth.Host/LiveHub.cs:301-320`

```csharp
private void AppendStream(AgentId agentId, string text, bool reasoning)
```

- [live · 06](../flows/live.md)

<a name="method-80"></a>

## `LiveHub.Attach`

`Shoggoth.Host` · `src/Shoggoth.Host/LiveHub.cs:103-115`

```csharp
private void Attach(ProjectContainer? container)
```

- [project · 13](../flows/project.md)

<a name="method-81"></a>

## `LiveHub.Attach`

`Shoggoth.Host` · `src/Shoggoth.Host/LiveHub.cs:117-140`

```csharp
private void Attach(AgentSupervisor? supervisor, KanbanService? kanban, TodoService? todos)
```

- [live · 01](../flows/live.md)

<a name="method-82"></a>

## `LiveHub.OnActiveChanged`

`Shoggoth.Host` · `src/Shoggoth.Host/LiveHub.cs:93-101`

```csharp
private void OnActiveChanged()
```

- [project · 13](../flows/project.md)

<a name="method-83"></a>

## `LiveHub.OnAgentEvent`

`Shoggoth.Host` · `src/Shoggoth.Host/LiveHub.cs:231-299`

```csharp
private void OnAgentEvent(AgentId agentId, AgentEvent agentEvent)
```

- [live · 04](../flows/live.md)
- [live · 05](../flows/live.md)
- [live · 09](../flows/live.md)
- [live · 10](../flows/live.md)
