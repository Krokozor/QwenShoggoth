# Поток ответа в чате · `live`

[Карта](../INDEX.md) · [Схема](../index.html#live) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/live.md) · [JSON 1](../graph/live-1.json) · [JSON 2](../graph/live-2.json)

LiveHub держит временный текст и вывод инструмента отдельно от истории диалога. Компонент Blazor перечитывает их при обновлении.

- **Владелец состояния** — LiveHub хранит временный StreamState и последние события отдельно для каждого AgentId.
- **Вход** — AgentSupervisor передаёт AgentId и AgentEvent через OnAgentEvent и отдельно сообщает о завершении хода через TurnEnded.
- **Выход** — Чат Blazor читает текст и рассуждения через GetStream, а состояние инструмента получает как LiveTool.
- **Правило** — После AssistantMessageEvent LiveHub очищает временный текст, а чат отображает сохранённое сообщение из ConversationSnapshot.
- **Сбой или отмена** — При отмене или исключении без AgentDoneEvent обработчик TurnEnded всё равно очищает буфер агента.

**Рядом**

- [Генерация и выполнение инструментов](agent-loop.md)
- [Повтор, отмена и завершение хода](retry-policy.md)
- [Сигналы внимания и восстановление](attention.md)

## Участники

- **A** Агент · `AgentSupervisor`
- **B** События · `LiveHub`
- **C** Буфер · `StreamState`
- **D** Чат · `AgentChat.razor`
- **E** Окно · `Blazor Server`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · B → A** · Вызов · Подписаться на сессии\
`OnAgentEvent · SessionsChanged · TurnEnded · CompactionChanged · HistoryChanged · SlotQueueChanged` · `src/Shoggoth.Host/LiveHub.cs:117-141`

**02 · D → B** · Вызов · Открыть чат\
`Hub.RecentEvents(AgentId) · Changed += OnChanged · StreamChanged += OnStreamChanged` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:514-528`

**03 · A → B** · Событие · Передать событие\
`SafeEvents.Invoke(OnAgentEvent, id, agentEvent, OnEventError)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1551-1582`

**04 · B → C** · Запись · Дописать фрагмент\
`TokenEvent | ReasoningEvent → AppendStream(AgentId, string, bool)` · `src/Shoggoth.Host/LiveHub.cs:233-249`

**05 · B → C** · Запись · Отследить инструмент\
`ToolCallStartedEvent → SetCurrentTool · ToolOutputEvent → AppendToolOutput · ToolCallFinishedEvent → ClearCurrentTool` · `src/Shoggoth.Host/LiveHub.cs:250-262`

**06 · B → D** · Событие · Сообщить о фрагменте\
`StreamChanged(AgentId) · StreamThrottle = 100 ms` · `src/Shoggoth.Host/LiveHub.cs:303-322`

**07 · D → E** · Событие · Перерисовать нужный чат\
`OnStreamChanged → InvokeAsync(RepaintAsync) → StateHasChanged()` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:991-999`

**08 · B → D** · Ответ · Получить снимок\
`GetStream(id) → (string Content, string Reasoning)? · GetCurrentTool(id) → LiveTool?` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:224-235`

**09 · B → C** · Запись · При фиксации очистить\
`AssistantMessageEvent → ClearStreamText · AgentDoneEvent | AgentErrorEvent → ClearStream` · `src/Shoggoth.Host/LiveHub.cs:263-276`

**10 · B → D** · Событие · Обновить список событий\
`RecentEventsCap · Changed()` · `src/Shoggoth.Host/LiveHub.cs:278-300`

**11 · A → B** · Событие · Завершить даже при отмене\
`TurnEnded(AgentId) → ClearStream → RaiseChanged` · `src/Shoggoth.Host/LiveHub.cs:181-194`

**12 · D → E** · Ответ · Перечитать диалог\
`RefreshAsync → FindSession → ConversationSnapshot() → StateHasChanged()` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:1006-1042`

**13 · D → B** · Вызов · Закрыть компонент\
`Changed -= OnChanged · StreamChanged -= OnStreamChanged` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:1368-1372`

## Связанные тесты

- Вывод инструмента отсутствует в RecentEvents `tests/Shoggoth.Host.Tests/LiveHubTests.cs:120-137`
- Текст не накапливается между итерациями `tests/Shoggoth.Host.Tests/LiveHubTests.cs:152-182`

## Методы C# в диапазонах шагов

- 01 · [LiveHub.Attach · 117-141](../catalog/methods-4.md#method-82)
- 03 · [AgentSupervisor.RunClaimedTurnAsync · 1430-1766](../catalog/methods-2.md#method-25)
- 04, 05, 09, 10 · [LiveHub.OnAgentEvent · 233-301](../catalog/methods-5.md#method-84)
- 06 · [LiveHub.AppendStream · 303-322](../catalog/methods-4.md#method-80)
- 11 · [LiveHub.OnSessionsChanged · 190-194](../catalog/methods-5.md#method-85)
- 11 · [LiveHub.OnTurnEnded · 181-188](../catalog/methods-5.md#method-86)
