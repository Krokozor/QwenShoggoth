# Методы C# · Часть 2

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-21"></a>

## `AgentSupervisor.RecordServerFallback`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2767-2798`

```csharp
private void RecordServerFallback(AgentSession session, string? pinned, string actualServerId)
```

- [slot · 02](../flows/slot-manager.md)

<a name="method-22"></a>

## `AgentSupervisor.RestoreSessions`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2476-2669`

```csharp
public int RestoreSessions()
```

- [state · 08](../flows/state.md)
- [state · 09](../flows/state.md)
- [state · 11](../flows/state.md)
- [state · 12](../flows/state.md)
- [state · 13](../flows/state.md)
- [human · 14](../flows/human.md)

<a name="method-23"></a>

## `AgentSupervisor.RetryMode`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1797-1802`

```csharp
private RetryModeKind RetryMode()
```

- [retry · 05](../flows/retry-policy.md)

<a name="method-24"></a>

## `AgentSupervisor.RouteFinalText`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1930-2019`

```csharp
private FinalTextRoute RouteFinalText(AgentSession session, string text, bool suppressPush, bool isUserTurn)
```

- [delegation · 07](../flows/delegation.md)
- [delegation · 08](../flows/delegation.md)
- [retry · 10](../flows/retry-policy.md)
- [attention · 01](../flows/attention.md)
- [attention · 03](../flows/attention.md)

<a name="method-25"></a>

## `AgentSupervisor.RunClaimedTurnAsync`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1422-1755`

```csharp
private async Task<TurnOutcome> RunClaimedTurnAsync(AgentSession session, CancellationToken cancellationToken, bool suppressFinalTextRouting)
```

- [turn · 11](../flows/agent-turn.md)
- [turn · 13](../flows/agent-turn.md)
- [state · 06](../flows/state.md)
- [loop · 06](../flows/agent-loop.md)
- [slot · 05](../flows/slot-manager.md)
- [slot · 13](../flows/slot-manager.md)
- [retry · 02](../flows/retry-policy.md)
- [retry · 04](../flows/retry-policy.md)
- [retry · 06](../flows/retry-policy.md)
- [retry · 09](../flows/retry-policy.md)
- [retry · 11](../flows/retry-policy.md)
- [retry · 12](../flows/retry-policy.md)
- [retry · 13](../flows/retry-policy.md)
- [live · 03](../flows/live.md)

<a name="method-26"></a>

## `AgentSupervisor.RunTurnAsync`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1386-1420`

```csharp
public async Task<TurnOutcome> RunTurnAsync(AgentId id, CancellationToken cancellationToken = default, bool suppressFinalTextRouting = false)
```

- [turn · 10](../flows/agent-turn.md)
- [retry · 14](../flows/retry-policy.md)

<a name="method-27"></a>

## `AgentSupervisor.RunUntilIdleAsync`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2307-2356`

```csharp
public async Task RunUntilIdleAsync(AgentId id, CancellationToken cancellationToken = default)
```

- [turn · 09](../flows/agent-turn.md)
- [turn · 14](../flows/agent-turn.md)

<a name="method-28"></a>

## `AgentSupervisor.RunWakeLoopAsync`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1319-1343`

```csharp
public async Task RunWakeLoopAsync(CancellationToken cancellationToken = default)
```

- [turn · 08](../flows/agent-turn.md)
- [human · 12](../flows/human.md)

<a name="method-29"></a>

## `AgentSupervisor.Send`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1276-1282`

```csharp
public void Send(AgentId id, string text, string from = Actors.Human, bool wake = true, IReadOnlyList<ChatAttachment>? attachments = null)
```

- [turn · 04](../flows/agent-turn.md)

<a name="method-30"></a>

## `AgentSupervisor.SpawnAndAssignAsync`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:556-588`

```csharp
public async Task<AgentId> SpawnAndAssignAsync(string profileId, string name, bool persistent, string? taskId, string actor, int slotPriority = 0, AgentId? spawnedBy = null, bool notify = false, string? taskNote = null, CancellationToken cancellationToken = default, string? gatewayModel = null)
```

- [delegation · 02](../flows/delegation.md)

<a name="method-31"></a>

## `Api.FramePumpAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/Api.cs:829-851`

```csharp
private static async Task FramePumpAsync(IBrowserHub hub, AgentId id, WebSocket ws, CancellationToken ct)
```

- [browser · 09](../flows/browser.md)

<a name="method-32"></a>

## `Api.InputPumpAsync`

`Shoggoth.Host` · `src/Shoggoth.Host/Api.cs:857-929`

```csharp
private static async Task InputPumpAsync(IBrowserHub hub, AgentId id, WebSocket ws, CancellationToken ct)
```

- [browser · 10](../flows/browser.md)

<a name="method-33"></a>

## `Api.MapShoggothApi`

`Shoggoth.Host` · `src/Shoggoth.Host/Api.cs:34-810`

```csharp
public static void MapShoggothApi(this WebApplication app)
```

- [turn · 02](../flows/agent-turn.md)
- [turn · 03](../flows/agent-turn.md)
- [attachments · 02](../flows/attachments.md)
- [attachments · 04](../flows/attachments.md)
- [attachments · 06](../flows/attachments.md)
- [board · 03](../flows/board.md)
- [board · 09](../flows/board.md)
- [git · 01](../flows/git.md)
- [jobs · 01](../flows/jobs.md)
- [browser · 05](../flows/browser.md)
- [browser · 08](../flows/browser.md)
- [browser · 11](../flows/browser.md)

<a name="method-34"></a>

## `AssignTaskTool.ExecuteAsync`

`Shoggoth.Core.Tools.Management` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:252-283`

```csharp
public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

- [delegation · 03](../flows/delegation.md)

<a name="method-35"></a>

## `AttentionService.Add`

`Shoggoth.Core.Events` · `src/Shoggoth.Core/Events/AttentionService.cs:122-137`

```csharp
private void Add(string agentId, AttentionSignalKind kind, DateTimeOffset ts, string text, bool notify)
```

- [attention · 06](../flows/attention.md)

<a name="method-36"></a>

## `AttentionService.Record`

`Shoggoth.Core.Events` · `src/Shoggoth.Core/Events/AttentionService.cs:58-59`

```csharp
public void Record(string agentId, AttentionSignalKind kind, string text, DateTimeOffset? timestamp = null)
```

- [attention · 06](../flows/attention.md)

<a name="method-37"></a>

## `AttentionService.Restore`

`Shoggoth.Core.Events` · `src/Shoggoth.Core/Events/AttentionService.cs:66-120`

```csharp
public void Restore(IEventLog events)
```

- [attention · 06](../flows/attention.md)
- [attention · 08](../flows/attention.md)
- [attention · 09](../flows/attention.md)
