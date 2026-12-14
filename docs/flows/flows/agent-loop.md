# Генерация и выполнение инструментов · `loop`

[Карта](../INDEX.md) · [Схема](../index.html#loop) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/loop.md) · [JSON 1](../graph/loop-1.json) · [JSON 2](../graph/loop-2.json)

В рамках одного хода модель может ответить текстом или запросить несколько инструментов. Результаты возвращаются в общий разговор, из которого цикл собирает следующий запрос.

- **Владелец состояния** — AgentLoop пополняет историю AgentSession под блокировкой ConversationGate, а AgentSupervisor сохраняет её.
- **Вход** — AgentLoopRequest передаёт историю, профиль, клиент ILlmClient, доступные инструменты и контекст их выполнения.
- **Выход** — RunAsync выдаёт поток AgentEvent с фрагментами ответа, вызовами инструментов и событиями завершения.
- **Правило** — AgentLoop добавляет ответ модели в историю до выполнения вызовов и связывает результаты с вызовами по ToolCallId.
- **Сбой или отмена** — При исчерпании лимита повторов пустого ответа цикл выдаёт AgentErrorEvent без записи пустого сообщения.

**Интерфейсы**

- [ILlmClient](../interfaces/ILlmClient.md)
- [IToolRegistry](../interfaces/IToolRegistry.md)
- [ITool](../interfaces/ITool.md)

**Рядом**

- [Выбор модели и срок аренды слота](slot-manager.md)
- [Поток ответа в чате](live.md)
- [Внешние инструменты через MCP](mcp.md)
- [Браузер агента и ручное управление](browser.md)

## Участники

- **A** Супервайзер · `AgentSupervisor`
- **B** Цикл · `AgentLoop`
- **C** История сессии · `List<ChatMessage>`
- **D** Клиент модели · `ILlmClient`
- **E** Реестр · `IToolRegistry`
- **F** Инструмент · `ITool`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Собрать входы хода\
`AgentLoopRequest { Conversation, ConversationGate, MessageIds, Llm, Tools, Profile, Context, MaxIterations }` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:3000-3058`

**02 · B → C** · Вызов · Прочитать контекст итерации\
`IReadOnlyList<ChatMessage> messages · TurnContext · PromptSnapshot.Render(messages)` · `src/Shoggoth.Core/Agents/AgentLoop.cs:45-72`

**03 · B → D** · Вызов · Отправить запрос модели\
`ILlmClient.StreamAsync(LlmRequest request, CancellationToken cancellationToken = default) → IAsyncEnumerable<LlmChunk>` · `src/Shoggoth.Core/Agents/AgentLoop.cs:74-104`

**04 · D → D** · Ответ · Прочитать ответ сервера\
`OpenAiLlmClient.StreamAsync → SendForStreamAsync → POST chat/completions → SSE data → ParseChunks(string json)` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:67-158`

**05 · D → B** · Ответ · Собрать фрагменты по индексу\
`LlmChunkKind.ContentDelta · ReasoningDelta · ToolCallStart · ToolCallArguments · Final` · `src/Shoggoth.Core/Agents/AgentLoop.cs:102-162`

**06 · B → A** · Событие · Передать события по мере чтения\
`AgentLoop.RunAsync(request, linkedCts.Token) → IAsyncEnumerable<AgentEvent> → OnAgentEvent(id, agentEvent)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1552-1582`

**07 · B → B** · Особый случай · Если ответ пуст\
`LoopGuard.RemoveDuplicates(...) · MaxEmptyRerolls · AgentErrorEvent` · `src/Shoggoth.Core/Agents/AgentLoop.cs:164-185`

**08 · B → C** · Запись · Добавить ответ ассистента\
`ChatMessage { Role = ChatRole.Assistant, ToolCalls, Usage, ServerId, Model } → AssistantMessageEvent` · `src/Shoggoth.Core/Agents/AgentLoop.cs:187-215`

**09 · B → A** · Событие · Если вызов терминальный\
`ToolPolicy.IsTerminalAllowed → TerminalToolCalledEvent(Name, ArgumentsJson) → AgentDoneEvent(null)` · `src/Shoggoth.Core/Agents/AgentLoop.cs:242-304`

**10 · B → E** · Вызов · Если вызов обычный\
`IToolRegistry.ExecuteAsync(string name, string argumentsJson, ToolContext context, CancellationToken) → Task<string>` · `src/Shoggoth.Core/Agents/AgentLoop.cs:306-389`

**11 · E → F** · Вызов · Найти и выполнить по имени\
`ITool.ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken) → Task<string>` · `src/Shoggoth.Core/Tools/IToolRegistry.cs:153-177`

**12 · F → A** · Событие · Во время исполнения\
`ToolContext.ReportOutput → ToolOutputSink(callId, chunk) → ToolOutputEvent` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:3052-3058`

**13 · B → C** · Особый случай · При отмене инструмента\
`OperationCanceledException → AddToolResponse(request, call.Id, content) → throw` · `src/Shoggoth.Core/Agents/AgentLoop.cs:390-409`

**14 · B → C** · Запись · Записать результаты и продолжить\
`FlushBatch(AgentLoopRequest, List<BatchResult>) → ChatMessage { Role = ChatRole.Tool, ToolCallId, DurationMs } → ToolCallFinishedEvent` · `src/Shoggoth.Core/Agents/AgentLoop.cs:595-647`

## Связанные тесты

- Обычный вызов возвращает результат модели до завершения хода. `tests/Shoggoth.Core.Tests/AgentLoopTests.cs:94-120`
- Запрещённый терминальный вызов не маршрутизируется. `tests/Shoggoth.Core.Tests/AgentLoopTests.cs:146-177`
- Повторный фрагмент начала вызова сохраняет накопленные аргументы. `tests/Shoggoth.Core.Tests/Wave2RegressionTests.cs:273-293`
- При отключённом лимите вызовов инструментов агент со старым maxTurns завершает ход на 301-й итерации. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:694-709`
- Явный лимит в одну итерацию останавливает цикл перед вторым запросом. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:711-721`

## Методы C# в диапазонах шагов

- 01, 12 · [AgentSupervisor.BuildLoopRequest · 2992-3059](../catalog/methods-1.md#method-14)
- 02, 03, 05, 07, 08, 09, 10, 13 · [AgentLoop.RunAsync · 22-529](../catalog/methods-1.md#method-8)
- 04 · [OpenAiLlmClient.StreamAsync · 67-158](../catalog/methods-6.md#method-109)
- 06 · [AgentSupervisor.RunClaimedTurnAsync · 1430-1766](../catalog/methods-2.md#method-25)
- 11 · [InMemoryToolRegistry.ExecuteAsync · 153-177](../catalog/methods-4.md#method-67)
- 14 · [AgentLoop.AddToConversation · 635-648](../catalog/methods-1.md#method-5)
- 14 · [AgentLoop.AddToolResponse · 616-628](../catalog/methods-1.md#method-6)
- 14 · [AgentLoop.FlushBatch · 595-604](../catalog/methods-1.md#method-7)
