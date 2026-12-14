# IBrowserHub · Browser

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/3) · QwenShoggoth `main`

Управляет вкладками по AgentId, навигацией, действиями на странице и передачей управления человеку.

Объявление в `src/Shoggoth.Core/Browser/IBrowserHub.cs:89-285`

## Контракт

```csharp
Task<BrowserOutcome<BrowserPageInfo>> NavigateAsync(AgentId agentId, string? url, BrowserNavAction action, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserPageInfo>> ClickAsync(AgentId agentId, string? selector, double? x, double? y, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserPageInfo>> TypeAsync(AgentId agentId, string selector, string text, bool submit, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserWaitInfo>> WaitAsync(AgentId agentId, string? selector, string? text, bool appear, int timeoutMs, CancellationToken cancellationToken = default)
Task<BrowserOutcome<byte[]>> ScreenshotAsync(AgentId agentId, bool fullPage, CancellationToken cancellationToken = default)
Task<BrowserOutcome<string>> ExtractTextAsync(AgentId agentId, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserPageInfo>> KeyAsync(AgentId agentId, string combo, string? selector, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserPageInfo>> SelectAsync(AgentId agentId, string selector, string value, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserPageInfo>> ScrollAsync(AgentId agentId, double deltaX, double deltaY, CancellationToken cancellationToken = default)
Task<BrowserOutcome<IReadOnlyList<BrowserFindMatch>>> FindAsync(AgentId agentId, string query, bool jump, CancellationToken cancellationToken = default)
Task<BrowserOutcome<string>> EvaluateAsync(AgentId agentId, string script, CancellationToken cancellationToken = default)
Task<BrowserOutcome<string>> FetchAsync(AgentId agentId, string url, string method, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserDownloadInfo>> DownloadAsync(AgentId agentId, int timeoutMs, CancellationToken cancellationToken = default)
Task<BrowserOutcome<BrowserPageInfo>> UploadAsync(AgentId agentId, string selector, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
Task<BrowserOutcome<IReadOnlyList<BrowserTabInfo>>> TabsAsync(AgentId agentId, string action, int? index, string? url, CancellationToken cancellationToken = default)
Task<BrowserOutcome<IReadOnlyList<BrowserLogEntry>>> ConsoleAsync(AgentId agentId, int limit, CancellationToken cancellationToken = default)
Task<BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>> NetworkAsync(AgentId agentId, int limit, CancellationToken cancellationToken = default)
bool HasPage(AgentId agentId)
Task<BrowserPageInfo?> EnsurePageAsync(AgentId agentId, CancellationToken cancellationToken = default)
Task<BrowserPageInfo?> GetPageInfoAsync(AgentId agentId, CancellationToken cancellationToken = default)
Task<BrowserOutcome<byte[]>> ScreenshotFrameAsync(AgentId agentId, int quality, CancellationToken cancellationToken = default)
Task SendMouseAsync(AgentId agentId, string action, double x, double y, string button, CancellationToken cancellationToken = default)
Task SendKeyAsync(AgentId agentId, string action, string key, CancellationToken cancellationToken = default)
bool TryBeginTakeover(AgentId agentId)
void EndTakeover(AgentId agentId)
IReadOnlyCollection<AgentId> GetLiveAgents()
long DownloadsCaptured { get; }
Task ClosePageAsync(AgentId agentId)
Task ClosePagesAsync(IEnumerable<AgentId> agentIds)
Task ShutdownAsync()
bool IsGuarded(AgentId agentId)
void SetGuarded(AgentId agentId, bool guarded)
event Action<BrowserHubEvent>? Changed
```

## Прямые реализации

- `PlaywrightBrowserHub` · `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs:35`

## Связанные сценарии

- [Браузер агента и ручное управление](../flows/browser.md)
