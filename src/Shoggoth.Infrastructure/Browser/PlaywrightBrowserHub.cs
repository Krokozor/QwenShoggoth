using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Playwright;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Browser;

namespace Shoggoth.Infrastructure.Browser;

/// <summary>
/// Хаб браузеров на Playwright (BROWSER.md §4): один Chromium-процесс на хост,
/// один persistent-контекст (глобальный профиль — куки общие для всех агентов,
/// «залогинься один раз, пользуются все»), по вкладке (Page) на агента.
///
/// Жизненный цикл (§4.3):
/// - ленивый старт: контекст поднимается при первой операции любого агента;
/// - вкладки создаются лениво при первом вызове агента, переиспользуются;
///   popup'ы (target=_blank) привязываются к агенту автоматически;
/// - падение браузера/вкладки: состояние сбрасывается, следующий вызов
///   поднимает браузер заново (профиль персистентен — куки переживают);
/// - сироты: при неудачном старте (профиль занят процессом от предыдущего
///   запуска) — best-effort зачистка через CIM и один повтор;
/// - LRU-вытеснение по MaxPages; idle-таймаут вкладок (PageIdleTimeoutMinutes,
///   по умолчанию выключен — решение владельца 2026-12-12 §1.11).
///
/// Скачивания (волна 2): page.Download перехватывается автоматически и кладётся
/// в «помойку» агента (agents/&lt;aid&gt;/downloads/, resolver wiring'ится из
/// Program.cs через ProjectRegistry.FindByAgent → IAgentStore.ResolveAgentPath);
/// тулза browser_download забирает последний файл (или ждёт его появления).
///
/// Потоки: операции одной вкладки сериализованы пер-агентным семафором;
/// разные агенты работают параллельно. Списки вкладок/буферы — под Sync-локом
/// агента. Гард takeover'а — отдельный словарь (переживает пересоздание
/// вкладок; волна 3 включает его из WS-оверлея).
/// </summary>
public sealed class PlaywrightBrowserHub : IBrowserHub, IAsyncDisposable
{
    private const int MaxExtractChars = 2_000_000;
    private const int SettleWindowMs = 1200;
    private const int SettlePollMs = 100;
    private const int DomReadyTimeoutMs = 5000;
    private const int ClickSettleDelayMs = 200;
    private const int AbsentPollMs = 200;
    private const int ConsoleBufferCap = 100;
    private const int NetworkBufferCap = 200;
    private const int FindCap = 50;

    // Best-effort CIM-зачистка сирот Chromium (KillOrphanProcessesAsync):
    // чтение вывода powershell и грейс на WaitForExit перед kill.
    private const int OrphanKillReadTimeoutMs = 15_000;
    private const int OrphanKillExitGraceMs = 2_000;

    private readonly BrowserConfig _config;
    private readonly string _userDataDir;
    private readonly Action<string>? _log;

    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly SemaphoreSlim _creationGate = new(1, 1);
    private readonly ConcurrentDictionary<AgentId, AgentBrowser> _pages = new();
    private readonly ConcurrentDictionary<AgentId, byte> _guards = new();
    private readonly Timer? _idleTimer;

    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private int _disposed;
    private string? _proxyServer; // T-11: Proxy из BrowserConfig (применяется при создании контекста)
    private long _downloadsCaptured;

    /// <summary>
    /// Состояние агента: вкладки (первая — основная, popup'ы добавляются),
    /// активная, сериализация операций, буферы загрузок/консоли/сети.
    /// </summary>
    private sealed class AgentBrowser
    {
        public List<IPage> Pages { get; } = [];

        public int Active;

        public readonly SemaphoreSlim Gate = new(1, 1);

        public DateTime LastUsedUtc = DateTime.UtcNow;

        /// <summary>Лок для Pages/Active/Downloads/ConsoleLogs/NetworkLogs.</summary>
        public readonly object Sync = new();

        public List<BrowserDownloadInfo> Downloads { get; } = [];

        public List<BrowserLogEntry> ConsoleLogs { get; } = [];

        public List<BrowserNetworkEntry> NetworkLogs { get; } = [];
    }

    public PlaywrightBrowserHub(BrowserConfig config, string userDataDir, Action<string>? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _userDataDir = userDataDir ?? throw new ArgumentNullException(nameof(userDataDir));
        _log = log;

        if (_config.PageIdleTimeoutMinutes > 0)
        {
            _idleTimer = new Timer(
                _ => _ = SweepIdleAsync(),
                null,
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1));
        }
    }

    /// <summary>
    /// Резолв «помойки» агента (каталог downloads/ для скачиваний). Провязывается
    /// из Program.cs (ProjectRegistry.FindByAgent → IAgentStore.ResolveAgentPath).
    /// Null — каталог недоступен (агент/проект удалён): скачивания пропускаются
    /// с логом.
    /// </summary>
    public Func<AgentId, string?>? DownloadsDirResolver { get; set; }

    /// <inheritdoc />
    public event Action<BrowserHubEvent>? Changed;

    // ── Навигация и ввод ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> NavigateAsync(
        AgentId agentId, string? url, BrowserNavAction action,
        CancellationToken cancellationToken = default)
    {
        if (action == BrowserNavAction.Goto && string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult(BrowserOutcome<BrowserPageInfo>.Failure(
                "для goto нужен url (с протоколом, например https://example.com)"));
        }

        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            switch (action)
            {
                case BrowserNavAction.Goto:
                    await page.GotoAsync(url!, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                    break;
                case BrowserNavAction.Back:
                    // CanGoBack в API нет — если истории нет, GoBackAsync сообщит сам.
                    await page.GoBackAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                    break;
                case BrowserNavAction.Forward:
                    await page.GoForwardAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                    break;
                case BrowserNavAction.Reload:
                    await page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                    break;
            }

            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> ClickAsync(
        AgentId agentId, string? selector, double? x, double? y,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            if (!string.IsNullOrWhiteSpace(selector))
            {
                var urlBefore = page.Url;
                await page.ClickAsync(selector);
                await SettleAsync(page, urlBefore, cancellationToken);
            }
            else
            {
                await page.Mouse.ClickAsync((float)x!.Value, (float)y!.Value);
                await Task.Delay(ClickSettleDelayMs, cancellationToken);
            }

            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> TypeAsync(
        AgentId agentId, string selector, string text, bool submit,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            await page.FillAsync(selector, text);
            if (submit)
            {
                var urlBefore = page.Url;
                await page.PressAsync(selector, "Enter");
                await SettleAsync(page, urlBefore, cancellationToken);
            }

            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> KeyAsync(
        AgentId agentId, string combo, string? selector,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            if (!string.IsNullOrWhiteSpace(selector))
            {
                await page.FocusAsync(selector);
            }

            await page.Keyboard.PressAsync(combo);
            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> SelectAsync(
        AgentId agentId, string selector, string value,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            await page.SelectOptionAsync(selector, value);
            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> ScrollAsync(
        AgentId agentId, double deltaX, double deltaY,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            await page.Mouse.WheelAsync((float)deltaX, (float)deltaY);
            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserPageInfo>> UploadAsync(
        AgentId agentId, string selector, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            await page.SetInputFilesAsync(selector, paths);
            return await ReadInfoAsync(page);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<BrowserWaitInfo>> WaitAsync(
        AgentId agentId, string? selector, string? text, bool appear, int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        // Операционный таймаут не должен душить условие ожидания: даём запас.
        var operationSeconds = Math.Max(_config.OperationTimeoutSeconds, (timeoutMs / 1000) + 5);
        return RunWithTimeoutAsync(
            agentId, TimeSpan.FromSeconds(operationSeconds), async page =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(selector))
                    {
                        await page.WaitForSelectorAsync(selector, new()
                        {
                            State = appear ? WaitForSelectorState.Visible : WaitForSelectorState.Detached,
                            Timeout = timeoutMs,
                        });
                    }
                    else if (appear)
                    {
                        await page.GetByText(text!).WaitForAsync(new()
                        {
                            State = WaitForSelectorState.Visible,
                            Timeout = timeoutMs,
                        });
                    }
                    else
                    {
                        // Исчезновение текста: поллинг count==0. Locator.WaitForAsync
                        // с Detached для никогда не существовавшего элемента надёжно
                        // не разрешается — не рискуем.
                        await WaitForTextAbsentAsync(page, text!, timeoutMs, cancellationToken);
                    }

                    return new BrowserWaitInfo(false);
                }
                catch (Exception ex) when (IsTimeout(ex))
                {
                    // Таймаут условия — результат, а не ошибка (BROWSER.md §5).
                    return new BrowserWaitInfo(true);
                }
            }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<byte[]>> ScreenshotAsync(
        AgentId agentId, bool fullPage, CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(
            agentId, OperationTimeout(),
            page => page.ScreenshotAsync(new()
            {
                FullPage = fullPage,
                Type = ScreenshotType.Png,
            }),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<string>> ExtractTextAsync(
        AgentId agentId, CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            var text = await page.EvaluateAsync<string>(
                "() => document.body ? document.body.innerText : ''");
            if (text.Length > MaxExtractChars)
            {
                text = text[..MaxExtractChars] + "\n…[обрезано: текст страницы превышает лимит]";
            }

            return text;
        }, cancellationToken);
    }

    // ── Волна 2: поиск, JS, fetch, вкладки, диагностика ─────────────────────

    /// <inheritdoc />
    public Task<BrowserOutcome<IReadOnlyList<BrowserFindMatch>>> FindAsync(
        AgentId agentId, string query, bool jump,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            var json = await page.EvaluateAsync<string>(FindScript, new { query, jump });
            return ParseFindMatches(json);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<string>> EvaluateAsync(
        AgentId agentId, string script,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            var result = await page.EvaluateAsync<string>(EvaluateScript, new { script });
            return Cap(result, 50_000);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<string>> FetchAsync(
        AgentId agentId, string url, string method,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async page =>
        {
            var json = await page.EvaluateAsync<string>(FetchScript, new { url, method });
            return ParseFetchResult(json);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BrowserOutcome<BrowserDownloadInfo>> DownloadAsync(
        AgentId agentId, int timeoutMs, CancellationToken cancellationToken = default)
    {
        if (!_pages.TryGetValue(agentId, out var browser))
        {
            return BrowserOutcome<BrowserDownloadInfo>.Failure(
                "у агента нет открытого браузера — скачивание начинается с действия " +
                "на странице (клик по ссылке с файлом), затем browser_download забирает файл");
        }

        var budget = Math.Clamp(timeoutMs, 100, 120_000);
        var deadline = DateTime.UtcNow.AddMilliseconds(budget);
        browser.LastUsedUtc = DateTime.UtcNow; // ожидание загрузки — агент жив (LRU)
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (browser.Sync)
            {
                if (browser.Downloads.Count > 0)
                {
                    var last = browser.Downloads[^1];
                    browser.Downloads.RemoveAt(browser.Downloads.Count - 1);
                    browser.LastUsedUtc = DateTime.UtcNow;
                    return BrowserOutcome<BrowserDownloadInfo>.Success(last);
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                return BrowserOutcome<BrowserDownloadInfo>.Failure(
                    $"нет загрузок за {budget} мс — скачивание начинается с клика " +
                    "по ссылке с файлом на странице");
            }

            await Task.Delay(AbsentPollMs, cancellationToken);
        }
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<IReadOnlyList<BrowserTabInfo>>> TabsAsync(
        AgentId agentId, string action, int? index, string? url,
        CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(agentId, OperationTimeout(), async (page, browser) =>
        {
            switch (action)
            {
                case "list":
                    break;
                case "new":
                    await CreatePageAsync(browser, agentId, url, cancellationToken);
                    break;
                case "switch":
                    lock (browser.Sync)
                    {
                        if (index is null || index < 0 || index >= browser.Pages.Count)
                        {
                            throw new InvalidOperationException(
                                $"нет вкладки с индексом {index?.ToString() ?? "null"} " +
                                $"(вкладок: {browser.Pages.Count})");
                        }

                        browser.Active = index.Value;
                    }

                    break;
                case "close":
                    await CloseTabAsync(browser, agentId, index, cancellationToken);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"неизвестное действие '{action}' (list/new/switch/close)");
            }

            return await ReadTabsAsync(browser);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<IReadOnlyList<BrowserLogEntry>>> ConsoleAsync(
        AgentId agentId, int limit, CancellationToken cancellationToken = default)
    {
        if (!_pages.TryGetValue(agentId, out var browser))
        {
            return Task.FromResult(
                BrowserOutcome<IReadOnlyList<BrowserLogEntry>>.Success([]));
        }

        lock (browser.Sync)
        {
            var take = Math.Clamp(limit, 1, ConsoleBufferCap);
            var start = Math.Max(0, browser.ConsoleLogs.Count - take);
            return Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserLogEntry>>.Success(
                [.. browser.ConsoleLogs.Skip(start)]));
        }
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>> NetworkAsync(
        AgentId agentId, int limit, CancellationToken cancellationToken = default)
    {
        if (!_pages.TryGetValue(agentId, out var browser))
        {
            return Task.FromResult(
                BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>.Success([]));
        }

        lock (browser.Sync)
        {
            var take = Math.Clamp(limit, 1, NetworkBufferCap);
            var start = Math.Max(0, browser.NetworkLogs.Count - take);
            return Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>.Success(
                [.. browser.NetworkLogs.Skip(start)]));
        }
    }

    // ── Волна 3: UI-наблюдение и takeover ───────────────────────────────────

    /// <inheritdoc />
    public bool HasPage(AgentId agentId) =>
        _pages.TryGetValue(agentId, out var browser) && HasLivePage(browser);

    /// <inheritdoc />
    public async Task<BrowserPageInfo?> EnsurePageAsync(
        AgentId agentId, CancellationToken cancellationToken = default)
    {
        var browser = await GetOrCreateBrowserAsync(agentId, cancellationToken);
        await browser.Gate.WaitAsync(cancellationToken);
        try
        {
            var page = ResolveActivePage(browser)
                ?? await CreatePageAsync(browser, agentId, null, cancellationToken);
            browser.LastUsedUtc = DateTime.UtcNow;
            return await ReadInfoAsync(page);
        }
        finally
        {
            browser.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<BrowserPageInfo?> GetPageInfoAsync(
        AgentId agentId, CancellationToken cancellationToken = default)
    {
        if (!_pages.TryGetValue(agentId, out var browser))
        {
            return null;
        }

        await browser.Gate.WaitAsync(cancellationToken);
        try
        {
            var page = ResolveActivePage(browser);
            if (page is null)
            {
                return null;
            }

            return await ReadInfoAsync(page);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            browser.Gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<BrowserOutcome<byte[]>> ScreenshotFrameAsync(
        AgentId agentId, int quality, CancellationToken cancellationToken = default)
    {
        var jpegQuality = Math.Clamp(quality, 10, 100);
        return RunWithTimeoutAsync(
            agentId, OperationTimeout(),
            page => page.ScreenshotAsync(new()
            {
                FullPage = false,
                Type = ScreenshotType.Jpeg,
                Quality = jpegQuality,
            }),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task SendMouseAsync(
        AgentId agentId, string action, double x, double y, string button,
        CancellationToken cancellationToken = default)
    {
        return RunInputAsync(agentId, async page =>
        {
            var mouseButton = button switch
            {
                "right" => MouseButton.Right,
                "middle" => MouseButton.Middle,
                _ => MouseButton.Left,
            };

            switch (action)
            {
                case "move":
                    await page.Mouse.MoveAsync((float)x, (float)y);
                    break;
                case "down":
                    await page.Mouse.DownAsync(new() { Button = mouseButton });
                    break;
                case "up":
                    await page.Mouse.UpAsync(new() { Button = mouseButton });
                    break;
                default:
                    throw new InvalidOperationException(
                        $"неизвестное mouse-действие '{action}' (move/down/up)");
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task SendKeyAsync(
        AgentId agentId, string action, string key,
        CancellationToken cancellationToken = default)
    {
        return RunInputAsync(agentId, page => action switch
        {
            "down" => page.Keyboard.DownAsync(key),
            "up" => page.Keyboard.UpAsync(key),
            _ => throw new InvalidOperationException(
                $"неизвестное key-действие '{action}' (down/up)"),
        }, cancellationToken);
    }

    /// <summary>
    /// Сырой ввод takeover'а: страница резолвится под гейтом, исключения
    /// летят вызывающему (WS-памп логирует и живёт дальше — стрим не рвём
    /// из-за одного кривого события). Таймаут — внутренний дефолт Playwright.
    /// </summary>
    private async Task RunInputAsync(
        AgentId agentId, Func<IPage, Task> action, CancellationToken ct)
    {
        if (!_pages.TryGetValue(agentId, out var browser))
        {
            throw new InvalidOperationException("у агента нет открытого браузера");
        }

        await browser.Gate.WaitAsync(ct);
        try
        {
            var page = ResolveActivePage(browser)
                ?? throw new InvalidOperationException("у агента нет открытой вкладки");
            await action(page);
        }
        finally
        {
            browser.Gate.Release();
        }
    }

    /// <inheritdoc />
    public bool TryBeginTakeover(AgentId agentId) => _guards.TryAdd(agentId, 0);

    /// <inheritdoc />
    public void EndTakeover(AgentId agentId) => _guards.TryRemove(agentId, out _);

    /// <inheritdoc />
    public IReadOnlyCollection<AgentId> GetLiveAgents() =>
        _pages.Keys.Where(HasPage).ToList();

    /// <inheritdoc />
    public long DownloadsCaptured => Volatile.Read(ref _downloadsCaptured);

    // ── Жизненный цикл вкладок ───────────────────────────────────────────────

    /// <inheritdoc />
    public async Task ClosePageAsync(AgentId agentId)
    {
        _guards.TryRemove(agentId, out _);
        if (_pages.TryRemove(agentId, out var browser))
        {
            // Снимок под локом: привязка popup'ов может добавлять вкладки
            // параллельно (перечисление живого списка — гонка).
            IPage[] pages;
            lock (browser.Sync)
            {
                pages = [.. browser.Pages];
                browser.Pages.Clear();
            }

            foreach (var page in pages)
            {
                try
                {
                    if (!page.IsClosed)
                    {
                        await page.CloseAsync();
                    }
                }
                catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException)
                {
                    // Вкладка уже мертва — ровно то, чего мы и добивались.
                }
            }

            Raise(new BrowserHubEvent(BrowserHubEventKind.Closed, agentId, string.Empty, string.Empty));
        }
    }

    /// <inheritdoc />
    public async Task ClosePagesAsync(IEnumerable<AgentId> agentIds)
    {
        foreach (var agentId in agentIds.ToList())
        {
            await ClosePageAsync(agentId);
        }
    }

    /// <inheritdoc />
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _idleTimer?.Dispose();
        foreach (var agentId in _pages.Keys.ToList())
        {
            await ClosePageAsync(agentId);
        }

        var context = Interlocked.Exchange(ref _context, null);
        if (context is not null)
        {
            try
            {
                await context.CloseAsync();
            }
            catch (Exception ex)
            {
                _log?.Invoke($"browser: сбой закрытия контекста: {ex.Message}");
            }
        }

        var playwright = Interlocked.Exchange(ref _playwright, null);
        playwright?.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await ShutdownAsync();

    // ── Гард takeover'а (волна 3 включает из WS-оверлея) ─────────────────────

    /// <inheritdoc />
    public bool IsGuarded(AgentId agentId) => _guards.ContainsKey(agentId);

    /// <inheritdoc />
    public void SetGuarded(AgentId agentId, bool guarded)
    {
        if (guarded)
        {
            _guards[agentId] = 0;
        }
        else
        {
            _guards.TryRemove(agentId, out _);
        }
    }

    // ── Ядро: контекст и вкладки ─────────────────────────────────────────────

    private async Task<IBrowserContext> EnsureContextAsync(CancellationToken ct)
    {
        // Shutdown уже прошёл (хост завершается) — не поднимаем браузер
        // заново: осиротевший Chromium после смерти хоста ни к чему.
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new InvalidOperationException(
                "браузер остановлен (хост завершает работу)");
        }

        if (_context is not null)
        {
            return _context;
        }

        await _launchGate.WaitAsync(ct);
        try
        {
            if (_context is not null)
            {
                return _context;
            }

            try
            {
                return await LaunchAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not BrowserUnavailableException)
            {
                // Чаще всего профиль занят сиротой от предыдущего запуска
                // (BROWSER.md §4.3): зачистить и повторить один раз.
                // BrowserUnavailableException — не про профиль, retry бессмысленен.
                _log?.Invoke($"browser: старт не удался ({ex.Message}) — зачистка сирот, повтор");
                await KillOrphanProcessesAsync();
                return await LaunchAsync(ct);
            }
        }
        finally
        {
            _launchGate.Release();
        }
    }

    private async Task<IBrowserContext> LaunchAsync(CancellationToken ct)
    {
        _playwright ??= await Playwright.CreateAsync();
        Directory.CreateDirectory(_userDataDir);

        var options = new BrowserTypeLaunchPersistentContextOptions
        {
            Headless = _config.Headless,
            ViewportSize = new ViewportSize
            {
                Width = _config.ViewportWidth,
                Height = _config.ViewportHeight,
            },
            AcceptDownloads = true,
            // Гашение автоматизационного отпечатка (BROWSER.md §8: максимум
            // шансов против антиботов, не гарантия).
            Args = ["--disable-blink-features=AutomationControlled"],
        };
        if (!string.IsNullOrWhiteSpace(_config.UserAgent))
        {
            options.UserAgent = _config.UserAgent;
        }
        if (!string.IsNullOrWhiteSpace(_config.Locale))
        {
            options.Locale = _config.Locale;
        }
        if (!string.IsNullOrWhiteSpace(_config.TimezoneId))
        {
            options.TimezoneId = _config.TimezoneId;
        }
        if (!string.IsNullOrWhiteSpace(_config.Proxy))
        {
            // Playwright принимает Proxy в BrowserContextOptions (не в Launch).
            // Сохраняем для применения при создании контекста.
            _proxyServer = _config.Proxy;
        }
        if (!string.IsNullOrWhiteSpace(_config.Channel))
        {
            options.Channel = _config.Channel;
        }

        if (!string.IsNullOrWhiteSpace(_config.ExecutablePath))
        {
            options.ExecutablePath = _config.ExecutablePath;
        }

        var context = await LaunchContextAsync(options);
        _context = context;

        // Стартовые вкладки persistent-контекста НЕ закрываем: в headed-режиме
        // закрытие последней вкладки роняет Chromium (процесс уходит на выход —
        // следующий Target.createTarget отвечает "Failed to open a new tab",
        // через пару секунд "browser has been closed"). Служебный about:blank
        // безвреден, а заодно страхует от «ноль вкладок» при закрытии вкладок
        // агентов. Вкладки per-агент создаются лениво, как раньше.
        return context;
    }

    /// <summary>
    /// Запуск контекста с деградацией: bundled Chromium не установлен, а
    /// channel/executablePath юзер не задавал явно — на Windows фолбэк на
    /// системный Edge (ноль скачиваний, «работает сразу»). Если и Edge нет —
    /// дружелюбная ошибка с инструкцией (лаунчер → Внешние ресурсы).
    /// </summary>
    private async Task<IBrowserContext> LaunchContextAsync(
        BrowserTypeLaunchPersistentContextOptions options)
    {
        var playwright = _playwright!;
        try
        {
            return await playwright.Chromium.LaunchPersistentContextAsync(_userDataDir, options);
        }
        catch (Exception ex) when (IsMissingExecutable(ex))
        {
            if (CanFallbackToSystemEdge(options))
            {
                _log?.Invoke(
                    "browser: bundled Chromium не найден — фолбэк на системный Edge (channel msedge)");
                options.Channel = "msedge";
                try
                {
                    return await playwright.Chromium.LaunchPersistentContextAsync(_userDataDir, options);
                }
                catch (Exception fallbackEx) when (IsMissingExecutable(fallbackEx))
                {
                    throw new BrowserUnavailableException(MissingExecutableMessage, fallbackEx);
                }
            }

            throw new BrowserUnavailableException(MissingExecutableMessage, ex);
        }
    }

    private const string MissingExecutableMessage =
        "Браузер не найден: bundled Chromium не установлен. Установи его через лаунчер " +
        "(Внешние ресурсы → Установить Chromium) либо укажи channel (\"msedge\"/\"chrome\") " +
        "или executablePath в config/browser.json.";

    private static bool IsMissingExecutable(Exception ex) =>
        ex is PlaywrightException px
        && (px.Message.Contains("Executable doesn't exist", StringComparison.OrdinalIgnoreCase)
            || px.Message.Contains("playwright install", StringComparison.OrdinalIgnoreCase));

    private static bool CanFallbackToSystemEdge(BrowserTypeLaunchPersistentContextOptions options) =>
        OperatingSystem.IsWindows()
        && string.IsNullOrWhiteSpace(options.Channel)
        && string.IsNullOrWhiteSpace(options.ExecutablePath);

    private async Task<AgentBrowser> GetOrCreateBrowserAsync(AgentId agentId, CancellationToken ct)
    {
        await EnsureContextAsync(ct);
        if (_pages.TryGetValue(agentId, out var existing) && HasLivePage(existing))
        {
            return existing;
        }

        await _creationGate.WaitAsync(ct);
        try
        {
            if (_pages.TryGetValue(agentId, out existing) && HasLivePage(existing))
            {
                return existing;
            }

            var browser = new AgentBrowser();
            try
            {
                await CreatePageAsync(browser, agentId, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsBrowserDead(ex))
            {
                // Контекст умер между проверкой и созданием вкладки: процесс
                // Chromium пал, либо юзер вручную закрыл все вкладки (headed —
                // последняя вкладка роняет браузер). Сбросить мёртвый контекст
                // и поднять заново (§4.3: профиль персистентен, куки на месте).
                // Без этого хаб залипает: _context указывает на мёртвый процесс,
                // и каждый следующий вызов падает тем же "has been closed".
                _log?.Invoke(
                    $"browser: вкладка не создана ({ex.Message}) — контекст мёртв, перезапуск");
                HandleBrowserDeath();
                await EnsureContextAsync(ct);
                await CreatePageAsync(browser, agentId, null, ct);
            }

            _pages[agentId] = browser;
            await EvictOverCapacityAsync(agentId);
            Raise(new BrowserHubEvent(BrowserHubEventKind.Spawned, agentId, "about:blank", string.Empty));
            return browser;
        }
        finally
        {
            _creationGate.Release();
        }
    }

    private static bool HasLivePage(AgentBrowser browser)
    {
        lock (browser.Sync)
        {
            return browser.Pages.Any(page =>
            {
                try
                {
                    return !page.IsClosed;
                }
                catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException)
                {
                    return false;
                }
            });
        }
    }

    private async Task<IPage> CreatePageAsync(
        AgentBrowser browser, AgentId agentId, string? url, CancellationToken ct)
    {
        var context = _context ?? throw new InvalidOperationException("контекст браузера не поднят");
        var page = await context.NewPageAsync();
        SubscribePage(browser, agentId, page);
        lock (browser.Sync)
        {
            browser.Pages.Add(page);
            browser.Active = browser.Pages.Count - 1;
        }

        if (!string.IsNullOrWhiteSpace(url))
        {
            await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        }

        return page;
    }

    private void SubscribePage(AgentBrowser browser, AgentId agentId, IPage page)
    {
        // Popup'ы (target=_blank) — вкладки агента: привязка + авто-активация
        // (решение владельца 2026-12-12, BROWSER.md §1.13).
        page.Popup += (_, popup) =>
        {
            try
            {
                SubscribePage(browser, agentId, popup);
                lock (browser.Sync)
                {
                    browser.Pages.Add(popup);
                    browser.Active = browser.Pages.Count - 1;
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"browser: привязка popup не удалась: {ex.Message}");
            }
        };

        page.Console += (_, message) =>
        {
            try
            {
                lock (browser.Sync)
                {
                    browser.ConsoleLogs.Add(
                        new BrowserLogEntry(message.Type, message.Text, message.Location));
                    while (browser.ConsoleLogs.Count > ConsoleBufferCap)
                    {
                        browser.ConsoleLogs.RemoveAt(0);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"browser: буфер консоли: {ex.Message}");
            }
        };

        page.Response += (_, response) =>
        {
            try
            {
                var method = response.Request?.Method ?? "?";
                lock (browser.Sync)
                {
                    browser.NetworkLogs.Add(
                        new BrowserNetworkEntry(method, response.Status, response.Url));
                    while (browser.NetworkLogs.Count > NetworkBufferCap)
                    {
                        browser.NetworkLogs.RemoveAt(0);
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"browser: буфер сети: {ex.Message}");
            }
        };

        page.Download += (_, download) => _ = HandleDownloadAsync(browser, agentId, download);
    }

    /// <summary>Активная живая вкладка (мертвые вычищаются); null — вкладок нет.</summary>
    private static IPage? ResolveActivePage(AgentBrowser browser)
    {
        lock (browser.Sync)
        {
            for (var i = browser.Pages.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (browser.Pages[i].IsClosed)
                    {
                        browser.Pages.RemoveAt(i);
                    }
                }
                catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException)
                {
                    browser.Pages.RemoveAt(i); // контекст мёртв
                }
            }

            if (browser.Pages.Count == 0)
            {
                return null;
            }

            browser.Active = Math.Clamp(browser.Active, 0, browser.Pages.Count - 1);
            return browser.Pages[browser.Active];
        }
    }

    private async Task CloseTabAsync(
        AgentBrowser browser, AgentId agentId, int? index, CancellationToken ct)
    {
        IPage? page;
        lock (browser.Sync)
        {
            if (index is null || index < 0 || index >= browser.Pages.Count)
            {
                throw new InvalidOperationException(
                    $"нет вкладки с индексом {index?.ToString() ?? "null"} " +
                    $"(вкладок: {browser.Pages.Count})");
            }

            page = browser.Pages[index.Value];
            browser.Pages.RemoveAt(index.Value);
            browser.Active = Math.Clamp(browser.Active, 0, Math.Max(0, browser.Pages.Count - 1));
        }

        try
        {
            if (!page.IsClosed)
            {
                await page.CloseAsync();
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException)
        {
            // Уже мертва.
        }

        // Последняя вкладка закрыта — агент «без браузера»: следующий вызов
        // создаст вкладку заново (ленивый спавн, §4.3).
        if (browser.Pages.Count == 0)
        {
            _pages.TryRemove(agentId, out _);
        }
    }

    private static async Task<IReadOnlyList<BrowserTabInfo>> ReadTabsAsync(AgentBrowser browser)
    {
        var tabs = new List<BrowserTabInfo>();
        List<IPage> snapshot;
        int active;
        lock (browser.Sync)
        {
            snapshot = [.. browser.Pages];
            active = browser.Active;
        }

        for (var i = 0; i < snapshot.Count; i++)
        {
            var page = snapshot[i];
            string url;
            string title;
            try
            {
                url = page.Url;
                title = await page.TitleAsync();
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException or ObjectDisposedException)
            {
                // Вкладка могла закрыться между снапшотом и чтением. Индекс
                // сохраняем (иначе switch/close попадут не туда) — пустые поля.
                url = string.Empty;
                title = string.Empty;
            }

            tabs.Add(new BrowserTabInfo(i, url, title, i == active));
        }

        return tabs;
    }

    /// <summary>LRU-вытеснение: сверх MaxPages закрываем самую давнюю вкладку агента.</summary>
    private async Task EvictOverCapacityAsync(AgentId justCreated)
    {
        if (_pages.Count <= _config.MaxPages)
        {
            return;
        }

        AgentBrowser? victim = null;
        AgentId victimId = default;
        foreach (var pair in _pages)
        {
            if (pair.Key.Equals(justCreated))
            {
                continue;
            }

            if (victim is null || pair.Value.LastUsedUtc < victim.LastUsedUtc)
            {
                victim = pair.Value;
                victimId = pair.Key;
            }
        }

        if (victim is null || !_pages.TryRemove(victimId, out _))
        {
            return;
        }

        // Снимок под локом (привязка popup'ов может добавлять вкладки).
        IPage[] pages;
        lock (victim.Sync)
        {
            pages = [.. victim.Pages];
            victim.Pages.Clear();
        }

        foreach (var page in pages)
        {
            try
            {
                if (!page.IsClosed)
                {
                    await page.CloseAsync();
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException)
            {
                // Уже мертва.
            }
        }

        // Событие закрытия — иначе нода 🌐 вытесненного агента висит в workspace
        // до следующего события (BROWSER.md §7.1: при вытеснении нода исчезает).
        Raise(new BrowserHubEvent(BrowserHubEventKind.Closed, victimId, string.Empty, string.Empty));
        _log?.Invoke(
            $"browser: LRU — закрыты вкладки агента {victimId.Value} " +
            $"(лимит {_config.MaxPages})");
    }

    private async Task SweepIdleAsync()
    {
        try
        {
            if (_config.PageIdleTimeoutMinutes <= 0)
            {
                return;
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(_config.PageIdleTimeoutMinutes);
            foreach (var pair in _pages.ToArray())
            {
                if (pair.Value.LastUsedUtc < cutoff)
                {
                    await ClosePageAsync(pair.Key);
                    _log?.Invoke($"browser: idle-таймаут — вкладки агента {pair.Key.Value} закрыты");
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"browser: idle-свип не удался: {ex.Message}");
        }
    }

    // ── Скачивания ───────────────────────────────────────────────────────────

    private async Task HandleDownloadAsync(AgentBrowser browser, AgentId agentId, IDownload download)
    {
        try
        {
            var dir = DownloadsDirResolver?.Invoke(agentId);
            if (string.IsNullOrEmpty(dir))
            {
                _log?.Invoke(
                    $"browser: скачивание пропущено — каталог данных агента недоступен ({agentId.Value})");
                return;
            }

            Directory.CreateDirectory(dir);
            var fileName = SanitizeFileName(download.SuggestedFilename);
            var path = UniquePath(dir, fileName);
            await download.SaveAsAsync(path);
            var size = new FileInfo(path).Length;
            Interlocked.Increment(ref _downloadsCaptured);

            lock (browser.Sync)
            {
                browser.Downloads.Add(new BrowserDownloadInfo(path, fileName, size, download.Url));
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"browser: скачивание не удалось: {ex.Message}");
        }
    }

    /// <summary>
    /// Зарезервированные имена устройств Windows — Path.GetInvalidFileNameChars
    /// их НЕ ловит, а SaveAs на таком имени падает (скачивание теряется).
    /// </summary>
    private static readonly HashSet<string> ReservedDeviceNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM0", "COM1", "COM2", "COM3", "COM4",
            "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4",
            "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

    private static string SanitizeFileName(string? suggested)
    {
        var name = Path.GetFileName(suggested ?? string.Empty).Trim();
        // "." / ".." — валидные для Path.GetFileName, но SaveAs в каталог
        // не файл: подменяем нейтральным именем.
        if (name.Length == 0 || name is "." or "..")
        {
            return "download";
        }

        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        // Зарезервированное имя устройства (CON, NUL, COM1…): префикс '_'
        // делает имя создаваемым, сохраняя узнаваемость.
        if (ReservedDeviceNames.Contains(Path.GetFileNameWithoutExtension(name)))
        {
            name = "_" + name;
        }

        return name;
    }

    private static string UniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 1;; i++)
        {
            candidate = Path.Combine(directory, $"{stem}_{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    // ── Ядро: исполнение операций ────────────────────────────────────────────

    private async Task<BrowserOutcome<T>> RunAsync<T>(
        AgentId agentId,
        Func<IPage, Task<T>> action,
        CancellationToken ct)
    {
        AgentBrowser browser;
        try
        {
            browser = await GetOrCreateBrowserAsync(agentId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsBrowserDead(ex))
        {
            HandleBrowserDeath();
            return BrowserOutcome<T>.Failure(
                "браузер или вкладка упали — следующий вызов поднимет браузер заново");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BrowserOutcome<T>.Failure(DescribeError(ex));
        }

        BrowserOutcome<T> outcome;
        BrowserHubEvent? navigation = null;
        await browser.Gate.WaitAsync(ct);
        try
        {
            var page = ResolveActivePage(browser);
            if (page is null)
            {
                page = await CreatePageAsync(browser, agentId, null, ct);
            }

            browser.LastUsedUtc = DateTime.UtcNow;
            var urlBefore = page.Url;
            outcome = BrowserOutcome<T>.Success(await action(page));
            navigation = await DetectNavigationAsync(agentId, page, urlBefore);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsBrowserDead(ex))
        {
            HandleBrowserDeath();
            outcome = BrowserOutcome<T>.Failure(
                "браузер или вкладка упали — следующий вызов поднимет браузер заново");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = BrowserOutcome<T>.Failure(DescribeError(ex));
        }
        finally
        {
            browser.Gate.Release();
        }

        if (navigation is not null)
        {
            Raise(navigation);
        }

        return outcome;
    }

    /// <summary>Вариант RunAsync с доступом ко всему состоянию агента (tabs).</summary>
    private async Task<BrowserOutcome<T>> RunAsync<T>(
        AgentId agentId,
        Func<IPage, AgentBrowser, Task<T>> action,
        CancellationToken ct)
    {
        AgentBrowser browser;
        try
        {
            browser = await GetOrCreateBrowserAsync(agentId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsBrowserDead(ex))
        {
            HandleBrowserDeath();
            return BrowserOutcome<T>.Failure(
                "браузер или вкладка упали — следующий вызов поднимет браузер заново");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BrowserOutcome<T>.Failure(DescribeError(ex));
        }

        BrowserOutcome<T> outcome;
        BrowserHubEvent? navigation = null;
        await browser.Gate.WaitAsync(ct);
        try
        {
            var page = ResolveActivePage(browser);
            if (page is null)
            {
                page = await CreatePageAsync(browser, agentId, null, ct);
            }

            browser.LastUsedUtc = DateTime.UtcNow;
            var urlBefore = page.Url;
            outcome = BrowserOutcome<T>.Success(await action(page, browser));
            navigation = await DetectNavigationAsync(agentId, page, urlBefore);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsBrowserDead(ex))
        {
            HandleBrowserDeath();
            outcome = BrowserOutcome<T>.Failure(
                "браузер или вкладка упали — следующий вызов поднимет браузер заново");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = BrowserOutcome<T>.Failure(DescribeError(ex));
        }
        finally
        {
            browser.Gate.Release();
        }

        if (navigation is not null)
        {
            Raise(navigation);
        }

        return outcome;
    }

    private async Task<BrowserOutcome<T>> RunWithTimeoutAsync<T>(
        AgentId agentId,
        TimeSpan operationTimeout,
        Func<IPage, Task<T>> action,
        CancellationToken external)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(external);
        timeout.CancelAfter(operationTimeout);
        try
        {
            return await RunAsync(agentId, action, timeout.Token);
        }
        catch (OperationCanceledException) when (!external.IsCancellationRequested)
        {
            // Сработал операционный таймаут (внешняя отмена пробрасывается наверх).
            return BrowserOutcome<T>.Failure(
                $"таймаут браузерной операции ({operationTimeout.TotalSeconds:0} с)");
        }
    }

    private async Task<BrowserOutcome<T>> RunWithTimeoutAsync<T>(
        AgentId agentId,
        TimeSpan operationTimeout,
        Func<IPage, AgentBrowser, Task<T>> action,
        CancellationToken external)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(external);
        timeout.CancelAfter(operationTimeout);
        try
        {
            return await RunAsync(agentId, action, timeout.Token);
        }
        catch (OperationCanceledException) when (!external.IsCancellationRequested)
        {
            return BrowserOutcome<T>.Failure(
                $"таймаут браузерной операции ({operationTimeout.TotalSeconds:0} с)");
        }
    }

    private TimeSpan OperationTimeout() => TimeSpan.FromSeconds(_config.OperationTimeoutSeconds);

    /// <summary>
    /// Смерть браузера/вкладки: сбрасываем контекст и реестр вкладок — все
    /// они мертвы вместе с процессом. Следующая операция поднимет браузер
    /// заново (профиль персистентен — куки на месте). Тяжесть осознанна:
    /// надёжнее, чем гадать, жив ли процесс (волна 1).
    /// </summary>
    private void HandleBrowserDeath()
    {
        var dead = _pages.Keys.ToList();
        foreach (var agentId in dead)
        {
            _pages.TryRemove(agentId, out _);
        }

        // События закрытия — ноды 🌐 мёртвых вкладок исчезают из workspace,
        // а не висят до следующего браузерного события.
        foreach (var agentId in dead)
        {
            Raise(new BrowserHubEvent(BrowserHubEventKind.Closed, agentId, string.Empty, string.Empty));
        }

        var context = Interlocked.Exchange(ref _context, null);
        _ = Task.Run(async () =>
        {
            try
            {
                if (context is not null)
                {
                    await context.CloseAsync();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"browser: закрытие мёртвого контекста: {ex.Message}");
            }
        });
    }

    private static bool IsBrowserDead(Exception ex) =>
        ex is ObjectDisposedException
        || (ex is PlaywrightException px && px.Message.Contains("has been closed", StringComparison.OrdinalIgnoreCase));

    private static bool IsTimeout(Exception ex) =>
        ex is TimeoutException
        || (ex is PlaywrightException px && px.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase));

    private static string DescribeError(Exception ex)
    {
        var message = ex.Message;
        return message.Length > 500 ? message[..500] + "…" : message;
    }

    private static async Task<BrowserPageInfo> ReadInfoAsync(IPage page)
    {
        var url = page.Url;
        string title;
        try
        {
            title = await page.TitleAsync();
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or ObjectDisposedException)
        {
            // Страница в середине навигации — заголовок недоступен, не фатально.
            title = string.Empty;
        }

        return new BrowserPageInfo(url, title);
    }

    /// <summary>
    /// Навигация после операции (url изменился) — событие Navigated
    /// (BROWSER.md §7.3, журнал browser.navigated). Null — навигации не было
    /// или вкладка недоступна (событие не критично, операцию не роняем).
    /// </summary>
    private static async Task<BrowserHubEvent?> DetectNavigationAsync(
        AgentId agentId, IPage page, string urlBefore)
    {
        try
        {
            if (page.IsClosed || string.Equals(urlBefore, page.Url, StringComparison.Ordinal))
            {
                return null;
            }

            var info = await ReadInfoAsync(page);
            return new BrowserHubEvent(
                BrowserHubEventKind.Navigated, agentId, info.Url, info.Title);
        }
        catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Дождаться смены url после клика/Enter (окно <see cref="SettleWindowMs"/>)
    /// и дождаться загрузки новой страницы. SPA-навигации без смены url не
    /// ловятся — для них у агента есть extract/screenshot.
    /// </summary>
    private static async Task SettleAsync(IPage page, string urlBefore, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(SettleWindowMs);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (page.Url != urlBefore)
            {
                break;
            }

            await Task.Delay(SettlePollMs, ct);
        }

        if (page.Url != urlBefore)
        {
            try
            {
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = DomReadyTimeoutMs });
            }
            catch (Exception ex) when (IsTimeout(ex) || ex is PlaywrightException)
            {
                // Страница могла «дочитать» позже — не фатально.
            }
        }
    }

    /// <summary>Поллинг исчезновения текста (см. WaitAsync: locator-Detached ненадёжен).</summary>
    private static async Task WaitForTextAbsentAsync(
        IPage page, string text, int timeoutMs, CancellationToken ct)
    {
        var locator = page.GetByText(text);
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await locator.CountAsync() == 0)
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"текст не исчез за {timeoutMs} мс");
            }

            await Task.Delay(AbsentPollMs, ct);
        }
    }

    private void Raise(BrowserHubEvent hubEvent)
    {
        var handler = Changed;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(hubEvent);
        }
        catch (Exception ex)
        {
            // Подписчик (LiveHub/журнал) не должен ронять браузерную операцию.
            _log?.Invoke($"browser: сбой подписчика события: {ex.Message}");
        }
    }

    /// <summary>
    /// Зачистка сирот Chromium, занявших профиль от предыдущего запуска
    /// (BROWSER.md §4.3). PowerShell + CIM по командной строке процесса —
    /// паттерн ShellService.FindLiveChildrenAsync (без System.Management).
    /// Best-effort: любая проблема — только лог, исключений нет.
    /// </summary>
    private async Task KillOrphanProcessesAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var escaped = _userDataDir.Replace("'", "''");
            var script = "Get-CimInstance Win32_Process | Where-Object { "
                + "($_.Name -eq 'chrome.exe' -or $_.Name -eq 'msedge.exe' -or $_.Name -eq 'headless_shell.exe') "
                + "-and $_.CommandLine -and $_.CommandLine.Contains('" + escaped + "') "
                + "} | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }";
            // -EncodedCommand (base64 UTF-16LE): путь профиля может содержать
            // кавычки/$/переносы — через -Command "..." они сломали бы команду.
            var encoded = System.Text.Encoding.Unicode.GetBytes(script);
            var psi = new ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(encoded)}")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return;
            }

            await process.StandardOutput.ReadToEndAsync()
                .WaitAsync(TimeSpan.FromMilliseconds(OrphanKillReadTimeoutMs));
            if (!process.WaitForExit(OrphanKillExitGraceMs))
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // Уже завершился.
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"browser: зачистка сирот не удалась: {ex.Message}");
        }
    }

    // ── JS-сниппеты и парсинг ───────────────────────────────────────────────

    /// <summary>
    /// Поиск текста (порт QP browser_find): TreeWalker по текстовым нодам
    /// (без script/style/noscript/template), cap 50, сниппет ±40 символов,
    /// абсолютная Y, видимость; jump — прокрутить к первому видимому.
    /// </summary>
    private const string FindScript = """
        (args) => {
            const q = args.query.toLowerCase();
            const results = [];
            let firstVisible = null;
            const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, {
                acceptNode: (node) => {
                    const parent = node.parentElement;
                    if (!parent) return NodeFilter.FILTER_REJECT;
                    const tag = parent.tagName;
                    if (tag === 'SCRIPT' || tag === 'STYLE' || tag === 'NOSCRIPT' || tag === 'TEMPLATE') {
                        return NodeFilter.FILTER_REJECT;
                    }
                    return node.nodeValue.toLowerCase().includes(q)
                        ? NodeFilter.FILTER_ACCEPT
                        : NodeFilter.FILTER_REJECT;
                },
            });
            let node;
            while ((node = walker.nextNode()) && results.length < 50) {
                const el = node.parentElement;
                const rect = el.getBoundingClientRect();
                const style = window.getComputedStyle(el);
                const visible = style.display !== 'none' && style.visibility !== 'hidden'
                    && rect.width > 0 && rect.height > 0;
                const text = node.nodeValue.trim();
                const idx = text.toLowerCase().indexOf(q);
                const start = Math.max(0, idx - 40);
                const snippet = (start > 0 ? '…' : '')
                    + text.slice(start, start + 120)
                    + (start + 120 < text.length ? '…' : '');
                results.push({
                    snippet,
                    y: Math.round(rect.top + window.scrollY),
                    visible,
                });
                if (visible && firstVisible === null) firstVisible = el;
            }
            if (args.jump && firstVisible !== null) {
                firstVisible.scrollIntoView({ block: 'center' });
            }
            return JSON.stringify(results);
        }
        """;

    /// <summary>
    /// Выполнение произвольного JS: выражение или функция, промисы ожидаются,
    /// результат — строка как есть, иначе JSON. Ошибка — текстом «Error: …».
    /// </summary>
    private const string EvaluateScript = """
        async (args) => {
            try {
                const fn = new Function('return (' + args.script + ')');
                let result = fn();
                if (typeof result === 'function') result = result();
                if (result && typeof result.then === 'function') result = await result;
                if (typeof result === 'string') return result;
                if (result === undefined) return 'undefined';
                return JSON.stringify(result, null, 2) ?? String(result);
            } catch (e) {
                return 'Error: ' + (e && e.message ? e.message : String(e));
            }
        }
        """;

    /// <summary>Fetch в контексте страницы (cookies/сессия), cap 50 КБ тела (паттерн QP).</summary>
    private const string FetchScript = """
        async (args) => {
            try {
                const response = await fetch(args.url, {
                    method: args.method,
                    credentials: 'include',
                });
                const body = await response.text();
                const capped = body.length > 50000
                    ? body.slice(0, 50000) + '\n…[обрезано: тело превышает 50 КБ]'
                    : body;
                return JSON.stringify({ status: response.status, ok: response.ok, body: capped });
            } catch (e) {
                return JSON.stringify({ error: e && e.message ? e.message : String(e) });
            }
        }
        """;

    private static IReadOnlyList<BrowserFindMatch> ParseFindMatches(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            json.Length == 0 ? "[]" : json);
        var matches = new List<BrowserFindMatch>();
        var index = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            matches.Add(new BrowserFindMatch(
                index,
                element.TryGetProperty("snippet", out var snippet) ? snippet.GetString() ?? "" : "",
                element.TryGetProperty("y", out var y) ? y.GetInt32() : 0,
                element.TryGetProperty("visible", out var visible) && visible.GetBoolean()));
            index++;
        }

        return matches;
    }

    private static string ParseFetchResult(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException(
                $"fetch не удался: {error.GetString()} (CORS/сеть — для обхода используй navigate+extract)");
        }

        var status = document.RootElement.TryGetProperty("status", out var s) ? s.GetInt32() : 0;
        var body = document.RootElement.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        return $"HTTP {status}\n{body}";
    }

    private static string Cap(string value, int max) =>
        value.Length > max ? value[..max] + "\n…[обрезано]" : value;
}