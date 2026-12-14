# Методы C# · Часть 3

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-38"></a>

## `BackgroundJobQueue.Enqueue`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/BackgroundJobQueue.cs:26-47`

```csharp
public BackgroundJob Enqueue(string type, string payloadJson, IReadOnlyList<BackgroundJobStep>? steps = null)
```

- [jobs · 02](../flows/jobs.md)

<a name="method-39"></a>

## `BackgroundJobQueue.TryDequeue`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/BackgroundJobQueue.cs:53-72`

```csharp
public BackgroundJob? TryDequeue(Func<BackgroundJob, bool>? filter = null)
```

- [jobs · 04](../flows/jobs.md)

<a name="method-40"></a>

## `BackgroundJobRunner.CompleteAsync`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:205-238`

```csharp
private static async Task<string> CompleteAsync(ILlmClient client, string? model, string systemPrompt, string prompt, CancellationToken cancellationToken)
```

- [jobs · 07](../flows/jobs.md)

<a name="method-41"></a>

## `BackgroundJobRunner.IsRunnable`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:130-138`

```csharp
private bool IsRunnable(BackgroundJob job)
```

- [jobs · 05](../flows/jobs.md)

<a name="method-42"></a>

## `BackgroundJobRunner.ProcessJobAsync`

`Shoggoth.Core.Background` · `src/Shoggoth.Core/Background/BackgroundJobRunner.cs:140-203`

```csharp
private async Task ProcessJobAsync(BackgroundJob job, CancellationToken cancellationToken)
```

- [jobs · 05](../flows/jobs.md)
- [jobs · 10](../flows/jobs.md)
- [jobs · 11](../flows/jobs.md)

<a name="method-43"></a>

## `BrowserNavigateTool.ExecuteAsync`

`Shoggoth.Core.Tools.Browser` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:111-136`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [browser · 01](../flows/browser.md)

<a name="method-44"></a>

## `CreateTaskTool.ExecuteAsync`

`Shoggoth.Core.Tools.Management` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:60-76`

```csharp
public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [board · 04](../flows/board.md)

<a name="method-45"></a>

## `DelegateTaskTool.ExecuteAsync`

`Shoggoth.Core.Tools.Management` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:827-897`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [delegation · 10](../flows/delegation.md)
- [delegation · 11](../flows/delegation.md)
- [delegation · 12](../flows/delegation.md)

<a name="method-46"></a>

## `FileAgentStore.AppendJsonl`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:392-398`

```csharp
private void AppendJsonl<T>(string relativePath, IReadOnlyList<T> items)
```

- [state · 05](../flows/state.md)

<a name="method-47"></a>

## `FileAgentStore.ReadJsonl`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:328-365`

```csharp
private IReadOnlyList<T> ReadJsonl<T>(string relativePath)
```

- [state · 10](../flows/state.md)

<a name="method-48"></a>

## `FileAgentStore.SaveState`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:90-96`

```csharp
public void SaveState(AgentStateRecord record)
```

- [state · 07](../flows/state.md)

<a name="method-49"></a>

## `FileAgentStore.SaveUpload`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:211-239`

```csharp
public string SaveUpload(string agentId, string fileName, byte[] content)
```

- [attachments · 03](../flows/attachments.md)

<a name="method-50"></a>

## `FileAgentStore.WriteJsonl`

`Shoggoth.Infrastructure.Storage` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:384-390`

```csharp
private void WriteJsonl<T>(string relativePath, IReadOnlyList<T> items)
```

- [state · 05](../flows/state.md)

<a name="method-51"></a>

## `GatewayDiscovery.Apply`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:260-282`

```csharp
private void Apply(Source source, List<GatewayModel> models)
```

- [discovery · 08](../flows/discovery.md)

<a name="method-52"></a>

## `GatewayDiscovery.ConfigureAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:78-93`

```csharp
public async Task ConfigureAsync(string url, string key, CancellationToken ct = default)
```

- [discovery · 07](../flows/discovery.md)

<a name="method-53"></a>

## `GatewayDiscovery.ExecuteAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:131-136`

```csharp
protected override async Task ExecuteAsync(CancellationToken stoppingToken)
```

- [discovery · 14](../flows/discovery.md)

<a name="method-54"></a>

## `GatewayDiscovery.FetchAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:189-218`

```csharp
private async Task<List<GatewayModel>> FetchAsync(Source source, CancellationToken ct)
```

- [discovery · 04](../flows/discovery.md)
- [discovery · 06](../flows/discovery.md)

<a name="method-55"></a>

## `GatewayDiscovery.GetServersAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:169-187`

```csharp
public async Task<string> GetServersAsync(CancellationToken ct = default)
```

- [discovery · 13](../flows/discovery.md)

<a name="method-56"></a>

## `GatewayDiscovery.RefreshAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:138-159`

```csharp
public async Task RefreshAsync(CancellationToken ct)
```

- [discovery · 14](../flows/discovery.md)

<a name="method-57"></a>

## `GatewayDiscovery.SwitchAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:95-114`

```csharp
public async Task SwitchAsync(ServerRoute route)
```

- [discovery · 07](../flows/discovery.md)

<a name="method-58"></a>

## `GatewayDiscovery.Validate`

`Shoggoth.Host` · `src/Shoggoth.Host/GatewayDiscovery.cs:65-76`

```csharp
private static Source Validate(string url, string key)
```

- [discovery · 03](../flows/discovery.md)

<a name="method-59"></a>

## `GatewayRedaction.Scrub`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/GatewayRedaction.cs:19-29`

```csharp
public static void Scrub(JsonObject payload)
```

- [inference · 07](../flows/inference.md)

<a name="method-60"></a>

## `GatewayRedaction.Visit`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/GatewayRedaction.cs:31-53`

```csharp
private static void Visit(JsonNode? node)
```

- [inference · 07](../flows/inference.md)
