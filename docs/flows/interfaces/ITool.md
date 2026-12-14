# ITool · Tools

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/14) · QwenShoggoth `main`

Содержит описание инструмента. При вызове получает аргументы в JSON и ToolContext, возвращает текст.

Объявление в `src/Shoggoth.Core/Tools/ITool.cs:9-22`

## Контракт

```csharp
ToolDefinition Definition { get; }
Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `McpTool` · `src/Shoggoth.Core/Mcp/McpToolRegistrar.cs:81`
- `McpStatusTool` · `src/Shoggoth.Core/Mcp/McpTools.cs:14`
- `McpReloadTool` · `src/Shoggoth.Core/Mcp/McpTools.cs:74`
- `ReviewTaskTool` · `src/Shoggoth.Core/Review/ReviewTools.cs:19`
- `BrowserNavigateTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:93`
- `BrowserScreenshotTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:171`
- `BrowserExtractTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:245`
- `BrowserClickTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:350`
- `BrowserTypeTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:402`
- `BrowserWaitTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:452`
- `BrowserKeyTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:534`
- `BrowserSelectTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:580`
- `BrowserScrollTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:626`
- `BrowserFindTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:668`
- `BrowserEvaluateTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:731`
- `BrowserFetchTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:776`
- `BrowserDownloadTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:824`
- `BrowserUploadTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:866`
- `BrowserTabsTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:955`
- `BrowserConsoleTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:1030`
- `BrowserNetworkTool` · `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs:1083`
- `EditFileTool` · `src/Shoggoth.Core/Tools/Files/EditFileTool.cs:21`
- `GrepTool` · `src/Shoggoth.Core/Tools/Files/GrepTool.cs:13`
- `ReadFileTool` · `src/Shoggoth.Core/Tools/Files/ReadFileTool.cs:15`
- `WriteFileTool` · `src/Shoggoth.Core/Tools/Files/WriteFileTool.cs:12`
- `GitStatusTool` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:52`
- `GitDiffTool` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:79`
- `GitLogTool` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:109`
- `GitCommitTool` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:139`
- `MergeBranchTool` · `src/Shoggoth.Core/Tools/Git/GitTools.cs:176`
- `LoadImageTool` · `src/Shoggoth.Core/Tools/Images/LoadImageTool.cs:27`
- `CreateTaskTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:46`
- `ListTasksTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:79`
- `MoveTaskTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:141`
- `TaskHistoryTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:185`
- `AssignTaskTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:233`
- `SpawnAgentTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:286`
- `KillAgentTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:367`
- `SendToAgentTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:412`
- `ListAgentsTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:521`
- `SetSlotPriorityTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:577`
- `SetWorkDirTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:618`
- `AgentStatusTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:670`
- `ReadAgentTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:733`
- `DelegateTaskTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:815`
- `PinFileTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:909`
- `UnpinFileTool` · `src/Shoggoth.Core/Tools/Management/ManagementTools.cs:954`
- `OutputSearch` · `src/Shoggoth.Core/Tools/OutputSearch.cs:9`
- `RebuildTool` · `src/Shoggoth.Core/Tools/SelfBuild/RebuildTool.cs:12`
- `ActivateShelfTool` · `src/Shoggoth.Core/Tools/Shelf/ShelfTools.cs:28`
- `DeactivateShelfTool` · `src/Shoggoth.Core/Tools/Shelf/ShelfTools.cs:106`
- `PtyStartTool` · `src/Shoggoth.Core/Tools/Shell/PtyTools.cs:39`
- `PtySendTool` · `src/Shoggoth.Core/Tools/Shell/PtyTools.cs:160`
- `PtyReadTool` · `src/Shoggoth.Core/Tools/Shell/PtyTools.cs:288`
- `ShellTool` · `src/Shoggoth.Core/Tools/Shell/ShellTool.cs:23`
- `TodoWriteTool` · `src/Shoggoth.Core/Tools/Todo/TodoWriteTool.cs:21`
- `WebFetchTool` · `src/Shoggoth.Core/Tools/Web/WebFetchTool.cs:43`

## Связанные сценарии

- [Генерация и выполнение инструментов](../flows/agent-loop.md)
- [Поручение и возврат отчёта](../flows/delegation.md)
- [Канбан и история карточки](../flows/board.md)
- [От назначения задачи до слияния](../flows/git.md)
- [Внешние инструменты через MCP](../flows/mcp.md)
- [Браузер агента и ручное управление](../flows/browser.md)
- [Самосборка и смена версии хоста](../flows/build.md)
