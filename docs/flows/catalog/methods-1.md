# Методы C# · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/methods) · QwenShoggoth `main`

Методы с телом в src, чьи строки пересекаются с шагами сценариев. Ссылка ведёт к определению. Совпадение строк само по себе не доказывает вызов. Для перегрузок сравните параметры и путь.

<a name="method-1"></a>

## `AgentInbox.DrainInbox`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:258-288`

```csharp
public bool DrainInbox(AgentSession session, Action<AgentSession> persistHistory)
```

- [turn · 12](../flows/agent-turn.md)
- [state · 02](../flows/state.md)
- [delegation · 06](../flows/delegation.md)
- [human · 13](../flows/human.md)

<a name="method-2"></a>

## `AgentInbox.PersistInbox`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:322-328`

```csharp
private void PersistInbox(AgentSession session)
```

- [state · 01](../flows/state.md)

<a name="method-3"></a>

## `AgentInbox.Send`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:73-149`

```csharp
public void Send(AgentId id, string text, string from = Actors.Human, bool wake = true, IReadOnlyList<ChatAttachment>? attachments = null)
```

- [turn · 05](../flows/agent-turn.md)
- [turn · 06](../flows/agent-turn.md)
- [turn · 07](../flows/agent-turn.md)
- [attachments · 07](../flows/attachments.md)

<a name="method-4"></a>

## `AgentInbox.ToUserChatMessage`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:334-348`

```csharp
private static ChatMessage ToUserChatMessage(AgentSession session, InboxMessage message)
```

- [attachments · 08](../flows/attachments.md)

<a name="method-5"></a>

## `AgentLoop.AddToConversation`

`Shoggoth.Core.Agents` · `src/Shoggoth.Core/Agents/AgentLoop.cs:635-648`

```csharp
private static void AddToConversation(AgentLoopRequest request, ChatMessage message)
```

- [loop · 14](../flows/agent-loop.md)

<a name="method-6"></a>

## `AgentLoop.AddToolResponse`

`Shoggoth.Core.Agents` · `src/Shoggoth.Core/Agents/AgentLoop.cs:616-628`

```csharp
private static void AddToolResponse(AgentLoopRequest request, string toolCallId, string content, long? durationMs = null)
```

- [loop · 14](../flows/agent-loop.md)

<a name="method-7"></a>

## `AgentLoop.FlushBatch`

`Shoggoth.Core.Agents` · `src/Shoggoth.Core/Agents/AgentLoop.cs:595-604`

```csharp
private static IEnumerable<AgentEvent> FlushBatch(AgentLoopRequest request, List<BatchResult> batch)
```

- [loop · 14](../flows/agent-loop.md)

<a name="method-8"></a>

## `AgentLoop.RunAsync`

`Shoggoth.Core.Agents` · `src/Shoggoth.Core/Agents/AgentLoop.cs:22-529`

```csharp
public async IAsyncEnumerable<AgentEvent> RunAsync(AgentLoopRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
```

- [loop · 02](../flows/agent-loop.md)
- [loop · 03](../flows/agent-loop.md)
- [loop · 05](../flows/agent-loop.md)
- [loop · 07](../flows/agent-loop.md)
- [loop · 08](../flows/agent-loop.md)
- [loop · 09](../flows/agent-loop.md)
- [loop · 10](../flows/agent-loop.md)
- [loop · 13](../flows/agent-loop.md)
- [inference · 11](../flows/inference.md)
- [human · 02](../flows/human.md)
- [human · 03](../flows/human.md)

<a name="method-9"></a>

## `AgentSupervisor.AcquireOrReuseTurnLease`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2688-2703`

```csharp
private SlotManager.TurnSlotLease AcquireOrReuseTurnLease(AgentSession session)
```

- [slot · 01](../flows/slot-manager.md)

<a name="method-10"></a>

## `AgentSupervisor.AcquireTurnLeaseForSession`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2737-2745`

```csharp
private SlotManager.TurnSlotLease AcquireTurnLeaseForSession(AgentSession session)
```

- [slot · 02](../flows/slot-manager.md)

<a name="method-11"></a>

## `AgentSupervisor.AnswerDecision`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1288-1312`

```csharp
public bool AnswerDecision(Guid id, string? answer)
```

- [human · 08](../flows/human.md)
- [human · 10](../flows/human.md)
- [human · 12](../flows/human.md)

<a name="method-12"></a>

## `AgentSupervisor.AssignTask`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2353-2429`

```csharp
public async Task AssignTask(AgentId id, string taskId, string actor = Actors.Human, bool notify = true, string? taskNote = null, CancellationToken cancellationToken = default)
```

- [delegation · 04](../flows/delegation.md)
- [delegation · 05](../flows/delegation.md)
- [git · 02](../flows/git.md)
- [git · 05](../flows/git.md)

<a name="method-13"></a>

## `AgentSupervisor.BuildAssignmentMessage`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2437-2453`

```csharp
private static string BuildAssignmentMessage(string taskId, TaskCard card)
```

- [delegation · 05](../flows/delegation.md)

<a name="method-14"></a>

## `AgentSupervisor.BuildLoopRequest`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2984-3051`

```csharp
private AgentLoopRequest BuildLoopRequest(AgentSession session, ILlmClient llm, string? llmModel, string llmServerId, bool llmVision)
```

- [loop · 01](../flows/agent-loop.md)
- [loop · 12](../flows/agent-loop.md)

<a name="method-15"></a>

## `AgentSupervisor.CancelTurn`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2204-2221`

```csharp
public bool CancelTurn(AgentId id)
```

- [retry · 08](../flows/retry-policy.md)

<a name="method-16"></a>

## `AgentSupervisor.CanRetryTurn`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1779-1794`

```csharp
private static bool CanRetryTurn(int attempts, DateTimeOffset? startedAt, RetryPolicySnapshot policy)
```

- [retry · 05](../flows/retry-policy.md)

<a name="method-17"></a>

## `AgentSupervisor.HasActiveDescendant`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1880-1904`

```csharp
private bool HasActiveDescendant(AgentId id)
```

- [attention · 02](../flows/attention.md)

<a name="method-18"></a>

## `AgentSupervisor.IsRetryableTurnError`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1769-1771`

```csharp
private static bool IsRetryableTurnError(Exception ex)
```

- [retry · 05](../flows/retry-policy.md)

<a name="method-19"></a>

## `AgentSupervisor.NotifySpawnerOfFailure`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2033-2092`

```csharp
private void NotifySpawnerOfFailure(AgentSession session, TurnOutcome outcome)
```

- [delegation · 09](../flows/delegation.md)
- [attention · 05](../flows/attention.md)

<a name="method-20"></a>

## `AgentSupervisor.PersistHistory`

`Shoggoth.Core.Runtime` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1815-1836`

```csharp
private void PersistHistory(AgentSession session)
```

- [state · 03](../flows/state.md)
- [state · 04](../flows/state.md)
