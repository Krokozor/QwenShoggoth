# События агента · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/signals) · QwenShoggoth `main`

Производные AgentEvent. Это типизированные события цикла генерации. Часть фрагментов живёт только в оперативной памяти. Ссылки ведут к прямым упоминаниям в src.

## `TokenEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:13`

```
TokenEvent(string Text)
```

- AgentLoop.cs · 109 · `src/Shoggoth.Core/Agents/AgentLoop.cs:109`
- LiveHub.cs · 242 · `src/Shoggoth.Host/LiveHub.cs:242`
- LiveHub.cs · 281 · `src/Shoggoth.Host/LiveHub.cs:281`

## `ReasoningEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:16`

```
ReasoningEvent(string Text)
```

- AgentLoop.cs · 115 · `src/Shoggoth.Core/Agents/AgentLoop.cs:115`
- LiveHub.cs · 245 · `src/Shoggoth.Host/LiveHub.cs:245`
- LiveHub.cs · 281 · `src/Shoggoth.Host/LiveHub.cs:281`

## `AssistantMessageEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:19`

```
AssistantMessageEvent(ChatMessage Message)
```

- AgentLoop.cs · 208 · `src/Shoggoth.Core/Agents/AgentLoop.cs:208`
- AgentSupervisor.cs · 1545 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1545`
- ChatExport.cs · 72 · `src/Shoggoth.Host/ChatExport.cs:72`
- LiveHub.cs · 261 · `src/Shoggoth.Host/LiveHub.cs:261`

## `ToolCallStartedEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:22`

```
ToolCallStartedEvent(string Name, string ArgumentsJson)
```

- AgentLoop.cs · 329 · `src/Shoggoth.Core/Agents/AgentLoop.cs:329`
- AgentSupervisor.cs · 1548 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1548`
- ChatExport.cs · 73 · `src/Shoggoth.Host/ChatExport.cs:73`
- LiveHub.cs · 248 · `src/Shoggoth.Host/LiveHub.cs:248`

## `ToolCallFinishedEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:29`

```
ToolCallFinishedEvent(string Name, string Result, long? DurationMs = null)
```

- AgentLoop.cs · 602 · `src/Shoggoth.Core/Agents/AgentLoop.cs:602`
- ChatExport.cs · 74 · `src/Shoggoth.Host/ChatExport.cs:74`
- LiveHub.cs · 258 · `src/Shoggoth.Host/LiveHub.cs:258`

## `ToolOutputEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:39`

```
ToolOutputEvent(string CallId, string Chunk)
```

- AgentSupervisor.cs · 3058 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:3058`
- ChatExport.cs · 77 · `src/Shoggoth.Host/ChatExport.cs:77`
- AgentChat.razor · 262 · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:262`
- LiveHub.cs · 254 · `src/Shoggoth.Host/LiveHub.cs:254`
- LiveHub.cs · 281 · `src/Shoggoth.Host/LiveHub.cs:281`

## `TerminalToolCalledEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:45`

```
TerminalToolCalledEvent(string Name, string ArgumentsJson)
```

- AgentLoop.cs · 301 · `src/Shoggoth.Core/Agents/AgentLoop.cs:301`
- AgentSupervisor.cs · 1560 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1560`
- TerminalRouter.cs · 37 · `src/Shoggoth.Core/Runtime/TerminalRouter.cs:37`
- ChatExport.cs · 78 · `src/Shoggoth.Host/ChatExport.cs:78`

## `AgentDoneEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:51`

```
AgentDoneEvent(string? FinalText)
```

- AgentLoop.cs · 213 · `src/Shoggoth.Core/Agents/AgentLoop.cs:213`
- AgentLoop.cs · 302 · `src/Shoggoth.Core/Agents/AgentLoop.cs:302`
- ProjectNameTrigger.cs · 37 · `src/Shoggoth.Core/Projects/ProjectNameTrigger.cs:37`
- AgentSupervisor.cs · 1557 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1557`
- ChatExport.cs · 79 · `src/Shoggoth.Host/ChatExport.cs:79`
- LiveHub.cs · 270 · `src/Shoggoth.Host/LiveHub.cs:270`

## `AgentErrorEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:54`

```
AgentErrorEvent(string Message)
```

- AgentLoop.cs · 178 · `src/Shoggoth.Core/Agents/AgentLoop.cs:178`
- AgentLoop.cs · 324 · `src/Shoggoth.Core/Agents/AgentLoop.cs:324`
- AgentLoop.cs · 528 · `src/Shoggoth.Core/Agents/AgentLoop.cs:528`
- AgentSupervisor.cs · 1565 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1565`
- ChatExport.cs · 82 · `src/Shoggoth.Host/ChatExport.cs:82`
- LiveHub.cs · 270 · `src/Shoggoth.Host/LiveHub.cs:270`

## `TokenUsageEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:57`

```
TokenUsageEvent(LlmUsage Usage)
```

- AgentLoop.cs · 157 · `src/Shoggoth.Core/Agents/AgentLoop.cs:157`
- AgentSupervisor.cs · 1552 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1552`
- LiveHub.cs · 234 · `src/Shoggoth.Host/LiveHub.cs:234`
