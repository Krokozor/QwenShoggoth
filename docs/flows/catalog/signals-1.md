# События агента · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/signals) · QwenShoggoth `main`

Производные AgentEvent. Это типизированные события цикла генерации. Часть фрагментов живёт только в оперативной памяти. Ссылки ведут к прямым упоминаниям в src.

## `TokenEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:13`

```
TokenEvent(string Text)
```

- AgentLoop.cs · 109 · `src/Shoggoth.Core/Agents/AgentLoop.cs:109`
- LiveHub.cs · 244 · `src/Shoggoth.Host/LiveHub.cs:244`
- LiveHub.cs · 283 · `src/Shoggoth.Host/LiveHub.cs:283`

## `ReasoningEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:16`

```
ReasoningEvent(string Text)
```

- AgentLoop.cs · 115 · `src/Shoggoth.Core/Agents/AgentLoop.cs:115`
- LiveHub.cs · 247 · `src/Shoggoth.Host/LiveHub.cs:247`
- LiveHub.cs · 283 · `src/Shoggoth.Host/LiveHub.cs:283`

## `AssistantMessageEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:19`

```
AssistantMessageEvent(ChatMessage Message)
```

- AgentLoop.cs · 208 · `src/Shoggoth.Core/Agents/AgentLoop.cs:208`
- AgentSupervisor.cs · 1553 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1553`
- ChatExport.cs · 72 · `src/Shoggoth.Host/ChatExport.cs:72`
- LiveHub.cs · 263 · `src/Shoggoth.Host/LiveHub.cs:263`

## `ToolCallStartedEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:22`

```
ToolCallStartedEvent(string Name, string ArgumentsJson)
```

- AgentLoop.cs · 329 · `src/Shoggoth.Core/Agents/AgentLoop.cs:329`
- AgentSupervisor.cs · 1556 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1556`
- ChatExport.cs · 73 · `src/Shoggoth.Host/ChatExport.cs:73`
- LiveHub.cs · 250 · `src/Shoggoth.Host/LiveHub.cs:250`

## `ToolCallFinishedEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:29`

```
ToolCallFinishedEvent(string Name, string Result, long? DurationMs = null)
```

- AgentLoop.cs · 602 · `src/Shoggoth.Core/Agents/AgentLoop.cs:602`
- ChatExport.cs · 74 · `src/Shoggoth.Host/ChatExport.cs:74`
- LiveHub.cs · 260 · `src/Shoggoth.Host/LiveHub.cs:260`

## `ToolOutputEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:39`

```
ToolOutputEvent(string CallId, string Chunk)
```

- AgentSupervisor.cs · 3066 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:3066`
- ChatExport.cs · 77 · `src/Shoggoth.Host/ChatExport.cs:77`
- AgentChat.razor · 266 · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:266`
- LiveHub.cs · 256 · `src/Shoggoth.Host/LiveHub.cs:256`
- LiveHub.cs · 283 · `src/Shoggoth.Host/LiveHub.cs:283`

## `TerminalToolCalledEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:45`

```
TerminalToolCalledEvent(string Name, string ArgumentsJson)
```

- AgentLoop.cs · 301 · `src/Shoggoth.Core/Agents/AgentLoop.cs:301`
- AgentSupervisor.cs · 1568 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1568`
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
- AgentSupervisor.cs · 1565 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1565`
- ChatExport.cs · 79 · `src/Shoggoth.Host/ChatExport.cs:79`
- LiveHub.cs · 272 · `src/Shoggoth.Host/LiveHub.cs:272`

## `AgentErrorEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:54`

```
AgentErrorEvent(string Message)
```

- AgentLoop.cs · 178 · `src/Shoggoth.Core/Agents/AgentLoop.cs:178`
- AgentLoop.cs · 324 · `src/Shoggoth.Core/Agents/AgentLoop.cs:324`
- AgentLoop.cs · 528 · `src/Shoggoth.Core/Agents/AgentLoop.cs:528`
- AgentSupervisor.cs · 1573 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1573`
- ChatExport.cs · 82 · `src/Shoggoth.Host/ChatExport.cs:82`
- LiveHub.cs · 272 · `src/Shoggoth.Host/LiveHub.cs:272`

## `TokenUsageEvent`

`AgentEvent` · `src/Shoggoth.Core/Agents/AgentEvent.cs:57`

```
TokenUsageEvent(LlmUsage Usage)
```

- AgentLoop.cs · 157 · `src/Shoggoth.Core/Agents/AgentLoop.cs:157`
- AgentSupervisor.cs · 1560 · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1560`
- LiveHub.cs · 236 · `src/Shoggoth.Host/LiveHub.cs:236`
