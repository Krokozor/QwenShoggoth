# Методы C# · Часть 5

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-84"></a>

## `LiveHub.OnTurnEnded`

`Shoggoth.Host` · `src/Shoggoth.Host/LiveHub.cs:179-186`

```csharp
private void OnTurnEnded(AgentId agentId)
```

- [retry · 07](../flows/retry-policy.md)
- [live · 11](../flows/live.md)

<a name="method-85"></a>

## `McpClient.CallToolAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpClient.cs:209-266`

```csharp
internal async Task<string> CallToolAsync(string toolName, JsonObject? arguments, Func<JsonObject, string>? formatSuccess, CancellationToken cancellationToken)
```

- [mcp · 09](../flows/mcp.md)
- [mcp · 11](../flows/mcp.md)

<a name="method-86"></a>

## `McpClient.InitializeAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpClient.cs:118-194`

```csharp
public async Task InitializeAsync(CancellationToken cancellationToken = default)
```

- [mcp · 03](../flows/mcp.md)

<a name="method-87"></a>

## `McpClient.RefreshToolsCoreAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpClient.cs:289-344`

```csharp
private async Task RefreshToolsCoreAsync(CancellationToken cancellationToken)
```

- [mcp · 04](../flows/mcp.md)

<a name="method-88"></a>

## `McpClient.SendRequestAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpClient.cs:372-375`

```csharp
private async Task<JsonObject?> SendRequestAsync(JsonObject request, CancellationToken cancellationToken)
```

- [mcp · 10](../flows/mcp.md)

<a name="method-89"></a>

## `McpClient.SendStdioAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpClient.cs:377-444`

```csharp
private async Task<JsonObject?> SendStdioAsync(JsonObject request, CancellationToken cancellationToken)
```

- [mcp · 10](../flows/mcp.md)

<a name="method-90"></a>

## `McpServerManager.CallSelectedAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpServerManager.cs:269-276`

```csharp
internal async Task<string> CallSelectedAsync(string serverName, string toolName, System.Text.Json.Nodes.JsonObject arguments, McpSelection selection, Func<string, string>? save, CancellationToken cancellationToken)
```

- [mcp · 08](../flows/mcp.md)

<a name="method-91"></a>

## `McpServerManager.CallToolAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpServerManager.cs:259-267`

```csharp
public async Task<string> CallToolAsync(string serverName, string toolName, System.Text.Json.Nodes.JsonObject? arguments, CancellationToken cancellationToken = default)
```

- [mcp · 08](../flows/mcp.md)

<a name="method-92"></a>

## `McpServerManager.ConnectCoreAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpServerManager.cs:126-174`

```csharp
private async Task<McpClient?> ConnectCoreAsync(McpServerConfig config, CancellationToken cancellationToken)
```

- [mcp · 02](../flows/mcp.md)

<a name="method-93"></a>

## `McpServerManager.GetOrReconnectAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpServerManager.cs:278-303`

```csharp
private async Task<McpClient> GetOrReconnectAsync(string serverName, CancellationToken cancellationToken)
```

- [mcp · 08](../flows/mcp.md)

<a name="method-94"></a>

## `McpTool.ExecuteAsync`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpToolRegistrar.cs:118-160`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [mcp · 07](../flows/mcp.md)

<a name="method-95"></a>

## `McpToolSearch.Available`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpToolSearch.cs:80-82`

```csharp
private bool Available(McpTool tool)
```

- [mcp · 06](../flows/mcp.md)

<a name="method-96"></a>

## `McpToolSearch.ForTurn`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpToolSearch.cs:48-74`

```csharp
public static McpToolSearch? ForTurn(AgentLoopRequest request)
```

- [mcp · 06](../flows/mcp.md)

<a name="method-97"></a>

## `McpToolSearch.Handles`

`Shoggoth.Core.Mcp` · `src/Shoggoth.Core/Mcp/McpToolSearch.cs:76-76`

```csharp
public bool Handles(string name)
```

- [mcp · 06](../flows/mcp.md)

<a name="method-98"></a>

## `MigratingTurnClient.MigrateIfNeeded`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/MigratingTurnClient.cs:92-138`

```csharp
private SlotManager.TurnSlotLease MigrateIfNeeded()
```

- [slot · 06](../flows/slot-manager.md)

<a name="method-99"></a>

## `MigratingTurnClient.StreamAsync`

`Shoggoth.Core.Slots` · `src/Shoggoth.Core/Slots/MigratingTurnClient.cs:61-83`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [slot · 07](../flows/slot-manager.md)
- [inference · 02](../flows/inference.md)

<a name="method-100"></a>

## `MoveTaskTool.ExecuteAsync`

`Shoggoth.Core.Tools.Management` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:157-177`

```csharp
public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [board · 07](../flows/board.md)

<a name="method-101"></a>

## `OpenAiLlmClient.BuildContentParts`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:372-404`

```csharp
private JsonArray BuildContentParts(ChatMessage message, bool allowImages)
```

- [attachments · 09](../flows/attachments.md)
- [attachments · 11](../flows/attachments.md)
- [inference · 06](../flows/inference.md)

<a name="method-102"></a>

## `OpenAiLlmClient.BuildPayload`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:230-292`

```csharp
private JsonObject BuildPayload(LlmRequest request)
```

- [inference · 05](../flows/inference.md)

<a name="method-103"></a>

## `OpenAiLlmClient.ParseChunks`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:445-557`

```csharp
private static IEnumerable<LlmChunk> ParseChunks(string json)
```

- [inference · 10](../flows/inference.md)

<a name="method-104"></a>

## `OpenAiLlmClient.StreamAsync`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:67-159`

```csharp
public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [loop · 04](../flows/agent-loop.md)
- [inference · 08](../flows/inference.md)
- [inference · 09](../flows/inference.md)
- [inference · 12](../flows/inference.md)

<a name="method-105"></a>

## `OpenAiLlmClient.TryBuildDataUrl`

`Shoggoth.Infrastructure.Llm` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:411-434`

```csharp
private string? TryBuildDataUrl(ChatAttachment attachment)
```

- [attachments · 11](../flows/attachments.md)
