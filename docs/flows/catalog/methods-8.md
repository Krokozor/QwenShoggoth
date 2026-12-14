# Методы C# · Часть 8

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-150"></a>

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

<a name="method-151"></a>

## `SlotManager.SyncGateway`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/SlotManager.Gateway.cs:69-121`

```csharp
public void SyncGateway(IReadOnlyList<(ServerEndpoint Endpoint, int Free)> snapshot)
```

- [discovery · 09](../flows/discovery.md)

<a name="method-152"></a>

## `SpawnAgentTool.ExecuteAsync`

`Shoggoth.Core.Tools.Management` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:316-364`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [delegation · 01](../flows/delegation.md)

<a name="method-153"></a>

## `TaskDependencies.Evaluate`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/TaskDependencies.cs:28-42`

```csharp
public static IReadOnlyDictionary<string, TaskReadiness> Evaluate(IReadOnlyList<TaskCard> cards)
```

- [board · 12](../flows/board.md)

<a name="method-154"></a>

## `TaskDescriptionService.Add`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/TaskDescriptionService.cs:94-140`

```csharp
public TaskDescriptionVersion Add(string taskId, string text, DescriptionVersionSource source, string? jobId, string actor, string? author = null, long? expectedRevision = null, string? sourceVersionId = null)
```

- [jobs · 09](../flows/jobs.md)

<a name="method-155"></a>

## `TaskHistoryService.ForTask`

`Shoggoth.Core.Board` · `src/Shoggoth.Core/Board/TaskHistoryService.cs:41-59`

```csharp
public IReadOnlyList<TaskHistoryEntry> ForTask(string taskId, int limit = 0)
```

- [board · 13](../flows/board.md)

<a name="method-156"></a>

## `TerminalRouter.RouteTerminal`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/TerminalRouter.cs:37-84`

```csharp
public void RouteTerminal(AgentSession session, TerminalToolCalledEvent called)
```

- [human · 04](../flows/human.md)

<a name="method-157"></a>

## `ToolPolicy.IsTerminalAllowed`

`Shoggoth.Core.Tools` · `src/Shoggoth.Core/Tools/ToolPolicy.cs:39-41`

```csharp
public static bool IsTerminalAllowed(AgentProfile profile, string toolName)
```

- [human · 01](../flows/human.md)

<a name="method-158"></a>

## `WatchdogLoop.RunAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/WatchdogLoop.cs:46-187`

```csharp
public async Task<int> RunAsync(CancellationToken cancellationToken = default)
```

- [build · 11](../flows/build.md)
