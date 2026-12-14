# Внешние инструменты через MCP · `mcp`

[Карта](../INDEX.md) · [Схема](../index.html#mcp) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/mcp.md) · [JSON 1](../graph/mcp-1.json) · [JSON 2](../graph/mcp-2.json)

Менеджер подключает MCP-серверы для всего хоста. Каждый проект получает свой каталог, а набор доступных операций определяется профилем агента.

- **Владелец состояния** — McpServerManager хранит подключения хоста, а IToolRegistry каждого проекта содержит доступные инструменты.
- **Вход** — McpServerConfig задаёт транспорт, а McpTool принимает JSON с аргументами операции.
- **Выход** — McpClient возвращает текст из result или локально отформатированную выборку для вызвавшего агента.
- **Правило** — McpClient заменяет каталог Tools только после проверки всех страниц ответа tools/list.
- **Сбой или отмена** — Если сервер повторяет nextCursor, загрузка каталога завершается с McpException и прежний список сохраняется.

**Интерфейсы**

- [ITool](../interfaces/ITool.md)
- [IToolRegistry](../interfaces/IToolRegistry.md)

**Рядом**

- [Генерация и выполнение инструментов](agent-loop.md)
- [От сообщения до хода агента](agent-turn.md)
- [Запуск и смена проекта](project.md)

## Участники

- **A** Хост · `Program`
- **B** Менеджер · `McpServerManager`
- **C** Клиент MCP · `McpClient`
- **D** Сервер MCP · `JSON-RPC 2.0`
- **E** Реестр проекта · `McpToolRegistrar`
- **F** Цикл агента · `AgentLoop`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Прочитать список серверов\
`McpConfigStore.Load(mcpFile, null) → ConfigProvider() → IReadOnlyList<McpServerConfig>` · `src/Shoggoth.Host/Program.cs:353-362`

**02 · B → C** · Вызов · Открыть соединение\
`ConnectAllAsync(ct) → ConnectAsync(config, ct) → client.InitializeAsync(ct)` · `src/Shoggoth.Core/Mcp/McpServerManager.cs:126-170`

**03 · C → D** · Вызов · Согласовать протокол\
`initialize(protocolVersion, capabilities, clientInfo) → serverInfo · notifications/initialized` · `src/Shoggoth.Core/Mcp/McpClient.cs:125-178`

**04 · D → C** · Ответ · Собрать все страницы каталога\
`tools/list → {tools[], nextCursor} → IReadOnlyList<McpToolInfo>` · `src/Shoggoth.Core/Mcp/McpClient.cs:289-344`

**05 · A → E** · Событие · Обновить живые проекты\
`ServersChanged + ContainersChanged → RegisterMcpTools() → McpToolRegistrar.RegisterAll(registry, manager)` · `src/Shoggoth.Host/Program.cs:797-825`

**06 · F → F** · Вызов · Сформировать набор на ход\
`McpToolSearch.ForTurn(request) → McpToolSearch? · ToolPolicy.IsRegistryAllowed(profile, name)` · `src/Shoggoth.Core/Mcp/McpToolSearch.cs:48-82`

**07 · F → B** · Вызов · Проверить аргументы вызова\
`McpTool.ExecuteAsync(argumentsJson, context, ct) → CallToolAsync(serverName, toolName, arguments, ct)` · `src/Shoggoth.Core/Mcp/McpToolRegistrar.cs:118-159`

**08 · B → C** · Вызов · При потере связи подключиться\
`GetOrReconnectAsync(serverName, ct) → McpClient · CallSelectedAsync(…)` · `src/Shoggoth.Core/Mcp/McpServerManager.cs:259-303`

**09 · C → D** · Вызов · Вызвать удалённую операцию\
`tools/call · {jsonrpc, id, method, params {name, arguments}}` · `src/Shoggoth.Core/Mcp/McpClient.cs:209-236`

**10 · D → C** · Ответ · Получить ответ по транспорту\
`SendStdioAsync(request, ct) | SendHttpAsync(request, ct) → JsonObject?` · `src/Shoggoth.Core/Mcp/McpClient.cs:372-441`

**11 · C → F** · Ответ · Вернуть текст или ошибку\
`result → ExtractText(result) | formatSuccess(result) · McpException` · `src/Shoggoth.Core/Mcp/McpClient.cs:236-265`

## Связанные тесты

- HTTP, передача типов аргументов и разбор SSE `tests/Shoggoth.Core.Tests/McpClientTests.cs:54-96`
- Процесс stdio, таймаут и захват stderr `tests/Shoggoth.Core.Tests/McpClientTests.cs:345-405`
- Поиск и вызов только разрешённых операций `tests/Shoggoth.Core.Tests/McpServerTests.cs:172-204`

## Методы C# в диапазонах шагов

- 02 · [McpServerManager.ConnectCoreAsync · 126-174](../catalog/methods-5.md#method-91)
- 03 · [McpClient.InitializeAsync · 118-194](../catalog/methods-5.md#method-85)
- 04 · [McpClient.RefreshToolsCoreAsync · 289-344](../catalog/methods-5.md#method-86)
- 06 · [McpToolSearch.Available · 80-82](../catalog/methods-5.md#method-94)
- 06 · [McpToolSearch.ForTurn · 48-74](../catalog/methods-5.md#method-95)
- 06 · [McpToolSearch.Handles · 76-76](../catalog/methods-5.md#method-96)
- 07 · [McpTool.ExecuteAsync · 118-160](../catalog/methods-5.md#method-93)
- 08 · [McpServerManager.CallSelectedAsync · 269-276](../catalog/methods-5.md#method-89)
- 08 · [McpServerManager.CallToolAsync · 259-267](../catalog/methods-5.md#method-90)
- 08 · [McpServerManager.GetOrReconnectAsync · 278-303](../catalog/methods-5.md#method-92)
- 09, 11 · [McpClient.CallToolAsync · 209-266](../catalog/methods-5.md#method-84)
- 10 · [McpClient.SendRequestAsync · 372-375](../catalog/methods-5.md#method-87)
- 10 · [McpClient.SendStdioAsync · 377-444](../catalog/methods-5.md#method-88)
