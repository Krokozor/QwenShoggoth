# Браузер агента и ручное управление · `browser`

[Карта](../INDEX.md) · [Схема](../index.html#browser) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/browser.md) · [JSON 1](../graph/browser-1.json) · [JSON 2](../graph/browser-2.json)

Команды агента и человека поступают в общий браузерный сервис. В режиме ручного управления WebSocket передаёт кадры человеку, а события ввода возвращает в активную вкладку агента.

- **Владелец состояния** — PlaywrightBrowserHub хранит вкладки и права ручного управления по AgentId в общем контексте браузера.
- **Вход** — BrowserNavigateTool передаёт AgentId, URL и BrowserNavAction, а ручной ввод поступает как BrowserInputMessage.
- **Выход** — Инструмент форматирует `BrowserOutcome<BrowserPageInfo>` в текст, а окно управления получает кадры через WebSocket.
- **Правило** — Пока в _guards есть запись для AgentId, TryBeginTakeover отклоняет повторный захват управления у этого агента.
- **Сбой или отмена** — При включённом сервисе без вкладки thumb и WebSocket возвращают 404, а state возвращает 200 с alive=false.

**Интерфейсы**

- [IBrowserHub](../interfaces/IBrowserHub.md)
- [ITool](../interfaces/ITool.md)

**Рядом**

- [Генерация и выполнение инструментов](agent-loop.md)
- [Поток ответа в чате](live.md)
- [От изображения до запроса модели](attachments.md)

## Участники

- **A** Инструмент · `BrowserNavigateTool`
- **B** Сервис браузера · `PlaywrightBrowserHub`
- **C** Вкладка · `IPage`
- **D** Окно управления · `BrowserOverlay.razor`
- **E** Клиент сокета · `browser-overlay.js`
- **F** HTTP и сокет · `Api`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Разобрать команду агента\
`BrowserNavigateTool.ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken) → IBrowserHub.NavigateAsync(...)` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:111-136`

**02 · B → C** · Вызов · Получить вкладку агента\
`GetOrCreateBrowserAsync(AgentId, CancellationToken) → Task<AgentBrowser> · CreatePageAsync(browser, agentId, null, ct)` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:861-904`

**03 · B → C** · Вызов · Выполнить навигацию\
`BrowserNavAction → IPage.GotoAsync, GoBackAsync, GoForwardAsync или ReloadAsync` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:113-144`

**04 · B → A** · Ответ · Вернуть результат инструменту\
`BrowserOutcome<BrowserPageInfo> → BrowserSupport.FormatPage(outcome) → string` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:1292-1350`

**05 · D → F** · Вызов · Показать превью по HTTP\
`GET /api/agents/{id}/browser/thumb → image/png · IBrowserHub.GetPageInfoAsync(AgentId)` · `src/Shoggoth.Host/Api.cs:374-429`

**06 · D → B** · Вызов · Навигация из окна Blazor\
`_hub.NavigateAsync(new AgentId(AgentId), url, action) → BrowserOutcome<BrowserPageInfo>` · `src/Shoggoth.Host/Components/BrowserOverlay.razor:180-201`

**07 · E → F** · Вызов · Открыть канал управления\
`browserOverlay.start(agentId, wrapEl, dotNetRef) → WebSocket /ws/browser/{agentId}` · `src/Shoggoth.Host/wwwroot/browser-overlay.js:80-119`

**08 · F → B** · Вызов · Проверить право управления\
`IBrowserHub.HasPage(id) → TryBeginTakeover(id) → bool` · `src/Shoggoth.Host/Api.cs:460-498`

**09 · F → E** · Событие · Передавать кадры человеку\
`FramePumpAsync → ScreenshotFrameAsync(id, quality: 70, ct) → WebSocketMessageType.Binary` · `src/Shoggoth.Host/Api.cs:833-855`

**10 · F → B** · Событие · Передавать ввод через API\
`InputPumpAsync → BrowserInputMessage.Kind → SendMouseAsync, ScrollAsync, SendKeyAsync` · `src/Shoggoth.Host/Api.cs:861-933`

**11 · F → B** · Ответ · Вернуть управление агенту\
`Task.WhenAny(frames, input) → linked.Cancel() → EndTakeover(id)` · `src/Shoggoth.Host/Api.cs:500-543`

## Связанные тесты

- При ручном управлении инструмент не запускает навигацию. `tests/Shoggoth.Core.Tests/BrowserToolsTests.cs:414-429`
- Снимок страницы остаётся доступным во время ручного управления. `tests/Shoggoth.Core.Tests/BrowserToolsTests.cs:475-490`
- Проверки единственного владельца на агента и повторного освобождения. `tests/Shoggoth.Core.Tests/BrowserToolsTests.cs:1321-1353`

## Методы C# в диапазонах шагов

- 01 · [BrowserNavigateTool.ExecuteAsync · 111-136](../catalog/methods-3.md#method-44)
- 02 · [PlaywrightBrowserHub.GetOrCreateBrowserAsync · 861-906](../catalog/methods-6.md#method-109)
- 03 · [PlaywrightBrowserHub.NavigateAsync · 113-144](../catalog/methods-6.md#method-110)
- 04 · [PlaywrightBrowserHub.RunAsync · 1292-1350](../catalog/methods-6.md#method-111)
- 05, 08, 11 · [Api.MapShoggothApi · 35-814](../catalog/methods-2.md#method-34)
- 09 · [Api.FramePumpAsync · 833-855](../catalog/methods-2.md#method-32)
- 10 · [Api.InputPumpAsync · 861-933](../catalog/methods-2.md#method-33)
