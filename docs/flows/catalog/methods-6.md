# Методы C# · Часть 6

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-106"></a>

## `OpenAiLlmClient.ParseChunks`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:444-556`

```csharp
private static IEnumerable<LlmChunk> ParseChunks(string json)
```

- [inference · 10](../flows/inference.md)

<a name="method-107"></a>

## `OpenAiLlmClient.ReadQueueAsync`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/GatewayQueue.cs:71-90`

```csharp
private async Task<(string? State, int? Position)> ReadQueueAsync(string ticket, CancellationToken token)
```

- [queue · 05](../flows/slot-queue.md)

<a name="method-108"></a>

## `OpenAiLlmClient.SendForStreamAsync`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/GatewayQueue.cs:13-33`

```csharp
private async Task<HttpResponseMessage> SendForStreamAsync(HttpRequestMessage request, Action<int?>? report, CancellationToken token)
```

- [queue · 04](../flows/slot-queue.md)

<a name="method-109"></a>

## `OpenAiLlmClient.StreamAsync`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:67-158`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [loop · 04](../flows/agent-loop.md)
- [inference · 08](../flows/inference.md)
- [inference · 09](../flows/inference.md)
- [inference · 12](../flows/inference.md)

<a name="method-110"></a>

## `OpenAiLlmClient.TryBuildDataUrl`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:410-433`

```csharp
private string? TryBuildDataUrl(ChatAttachment attachment)
```

- [attachments · 11](../flows/attachments.md)

<a name="method-111"></a>

## `PlaywrightBrowserHub.GetOrCreateBrowserAsync`

`Shoggoth.Infrastructure.Browser` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:861-906`

```csharp
private async Task<AgentBrowser> GetOrCreateBrowserAsync(AgentId agentId, CancellationToken ct)
```

- [browser · 02](../flows/browser.md)

<a name="method-112"></a>

## `PlaywrightBrowserHub.NavigateAsync`

`Shoggoth.Infrastructure.Browser` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:113-144`

```csharp
public Task<BrowserOutcome<BrowserPageInfo>> NavigateAsync(AgentId agentId, string? url, BrowserNavAction action, CancellationToken cancellationToken = default)
```

- [browser · 03](../flows/browser.md)

<a name="method-113"></a>

## `PlaywrightBrowserHub.RunAsync`

`Shoggoth.Infrastructure.Browser` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:1292-1350`

```csharp
private async Task<BrowserOutcome<T>> RunAsync<T>(AgentId agentId, Func<IPage, Task<T>> action, CancellationToken ct)
```

- [browser · 04](../flows/browser.md)

<a name="method-114"></a>

## `PriorityGate.AcquireAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:86-87`

```csharp
public Task AcquireAsync(int priority, CancellationToken cancellationToken = default)
```

- [slot · 09](../flows/slot-manager.md)

<a name="method-115"></a>

## `PriorityGate.AcquireAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:89-127`

```csharp
internal async Task AcquireAsync(int priority, string? agentId, CancellationToken cancellationToken)
```

- [slot · 09](../flows/slot-manager.md)

<a name="method-116"></a>

## `PriorityGate.CompleteNext`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:151-170`

```csharp
private void CompleteNext()
```

- [slot · 14](../flows/slot-manager.md)

<a name="method-117"></a>

## `PriorityGate.PositionOf`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:174-182`

```csharp
internal int? PositionOf(string agentId)
```

- [queue · 02](../flows/slot-queue.md)

<a name="method-118"></a>

## `PriorityGate.Release`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:130-145`

```csharp
public void Release()
```

- [slot · 14](../flows/slot-manager.md)

<a name="method-119"></a>

## `PriorityGate.UpdateRemoteCapacity`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:43-53`

```csharp
internal void UpdateRemoteCapacity(int total, int free)
```

- [discovery · 10](../flows/discovery.md)

<a name="method-120"></a>

## `PriorityGate.Waiter.Precedes`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/PriorityGate.cs:188-189`

```csharp
public bool Precedes(Waiter other)
```

- [queue · 02](../flows/slot-queue.md)

<a name="method-121"></a>

## `ProjectContainer.Pause`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectContainer.cs:158-203`

```csharp
public void Pause()
```

- [project · 11](../flows/project.md)

<a name="method-122"></a>

## `ProjectContainer.Resume`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectContainer.cs:209-218`

```csharp
public void Resume(CancellationToken hostToken)
```

- [project · 12](../flows/project.md)

<a name="method-123"></a>

## `ProjectRegistry.LoadAll`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:64-89`

```csharp
public int LoadAll()
```

- [project · 05](../flows/project.md)
- [project · 07](../flows/project.md)

<a name="method-124"></a>

## `ProjectRegistry.SetActive`

`Shoggoth.Core.Projects` · `src/Shoggoth.Core/Projects/ProjectRegistry.cs:180-203`

```csharp
public bool SetActive(string projectId)
```

- [project · 10](../flows/project.md)

<a name="method-125"></a>

## `ProjectWakeService.ExecuteAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/ProjectWakeService.cs:13-18`

```csharp
protected override Task ExecuteAsync(CancellationToken stoppingToken)
```

- [project · 09](../flows/project.md)

<a name="method-126"></a>

## `RebuildGate.Check`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildGate.cs:17-48`

```csharp
public static GateResult Check(AgentSupervisor supervisor, KanbanService kanban)
```

- [build · 03](../flows/build.md)

<a name="method-127"></a>

## `RebuildService.RebuildAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:65-86`

```csharp
public async Task<RebuildResult> RebuildAsync(CancellationToken cancellationToken = default)
```

- [build · 02](../flows/build.md)

<a name="method-128"></a>

## `RebuildService.RebuildCoreAsync`

`Shoggoth.Core.SelfBuild` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:125-203`

```csharp
private async Task<RebuildResult> RebuildCoreAsync(CancellationToken cancellationToken)
```

- [build · 04](../flows/build.md)
- [build · 05](../flows/build.md)
- [build · 07](../flows/build.md)
- [build · 08](../flows/build.md)
