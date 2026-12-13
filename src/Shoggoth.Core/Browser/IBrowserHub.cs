using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Browser;

/// <summary>Действие навигации (browser_navigate).</summary>
public enum BrowserNavAction
{
    /// <summary>Открыть url.</summary>
    Goto,

    /// <summary>Назад по истории.</summary>
    Back,

    /// <summary>Вперёд по истории.</summary>
    Forward,

    /// <summary>Перезагрузить.</summary>
    Reload,
}

/// <summary>Состояние вкладки: текущий url и заголовок.</summary>
/// <param name="Url">Текущий url (после операции).</param>
/// <param name="Title">Заголовок страницы (пустая строка, если недоступен).</param>
public readonly record struct BrowserPageInfo(string Url, string Title);

/// <summary>Результат browser_wait.</summary>
/// <param name="TimedOut">Условие не наступило за отведённое время.</param>
public readonly record struct BrowserWaitInfo(bool TimedOut);

/// <summary>
/// Результат браузерной операции: успех со значением либо ошибка текстом
/// (конвенция тулз: агент видит «Error: ...» и может восстановиться).
/// </summary>
public readonly record struct BrowserOutcome<T>(bool Ok, T? Value, string? Error)
{
    public static BrowserOutcome<T> Success(T value) => new(true, value, null);

    public static BrowserOutcome<T> Failure(string error) => new(false, default, error);
}

/// <summary>Тип события жизненного цикла вкладки (BROWSER.md §7.3).</summary>
public enum BrowserHubEventKind
{
    /// <summary>Вкладка создана (ленивый спавн при первом вызове агента).</summary>
    Spawned,

    /// <summary>Вкладка закрыта (kill агента / пауза проекта / shutdown).</summary>
    Closed,

    /// <summary>Навигация произошла (url/title изменились).</summary>
    Navigated,
}

/// <summary>Событие хаба для UI (LiveHub, волна 3) и журнала домена.</summary>
public sealed record BrowserHubEvent(
    BrowserHubEventKind Kind,
    AgentId AgentId,
    string Url,
    string Title);

/// <summary>Совпадение browser_find: сниппет текста, абсолютная Y, видимость.</summary>
public sealed record BrowserFindMatch(int Index, string Snippet, int Y, bool Visible);

/// <summary>Сообщение консоли страницы (кольцевой буфер хаба).</summary>
public sealed record BrowserLogEntry(string Kind, string Text, string? Location);

/// <summary>Сетевой запрос страницы (кольцевой буфер хаба; тела не храним).</summary>
public sealed record BrowserNetworkEntry(string Method, int Status, string Url);

/// <summary>Вкладка агента (browser_tabs list).</summary>
public sealed record BrowserTabInfo(int Index, string Url, string Title, bool Active);

/// <summary>
/// Скачанный файл: путь в помойке агента (agents/&lt;aid&gt;/downloads/),
/// имя, размер, url-источник.
/// </summary>
public sealed record BrowserDownloadInfo(string Path, string FileName, long SizeBytes, string Url);

/// <summary>
/// Хаб браузеров агентов (BROWSER.md §4): один браузер на хост, один общий
/// профиль (куки общие — «залогинься один раз, пользуются все»), по вкладке
/// (Page) на агента. Реализация — Infrastructure/Browser (Playwright);
/// домен знает только этот интерфейс (guard-тесты слоёв).
///
/// Все операции ленивы: первая операция агента создаёт вкладку, последующие
/// переиспользуют её. Ошибки — через <see cref="BrowserOutcome"/>, исключения
/// наружу не выпускаются (кроме отмены вызывающей стороны).
/// </summary>
public interface IBrowserHub
{
    /// <summary>Навигация: goto(url) / back / forward / reload. Возвращает состояние вкладки.</summary>
    Task<BrowserOutcome<BrowserPageInfo>> NavigateAsync(
        AgentId agentId, string? url, BrowserNavAction action,
        CancellationToken cancellationToken = default);

    /// <summary>Клик: по селектору либо по координатам (x, y). Возвращает состояние вкладки.</summary>
    Task<BrowserOutcome<BrowserPageInfo>> ClickAsync(
        AgentId agentId, string? selector, double? x, double? y,
        CancellationToken cancellationToken = default);

    /// <summary>Ввод текста в поле (селектор); submit — нажать Enter после ввода.</summary>
    Task<BrowserOutcome<BrowserPageInfo>> TypeAsync(
        AgentId agentId, string selector, string text, bool submit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ждать условие: селектор/текст появились (appear) или исчезли (absent).
    /// Таймаут условия — не ошибка, а результат (TimedOut).
    /// </summary>
    Task<BrowserOutcome<BrowserWaitInfo>> WaitAsync(
        AgentId agentId, string? selector, string? text, bool appear, int timeoutMs,
        CancellationToken cancellationToken = default);

    /// <summary>Скриншот вкладки (PNG-байты); fullPage — вся страница целиком.</summary>
    Task<BrowserOutcome<byte[]>> ScreenshotAsync(
        AgentId agentId, bool fullPage,
        CancellationToken cancellationToken = default);

    /// <summary>Текст страницы (innerText) для построчного извлечения тулзой.</summary>
    Task<BrowserOutcome<string>> ExtractTextAsync(
        AgentId agentId,
        CancellationToken cancellationToken = default);

    // ── Волна 2: ввод, вкладки, диагностика ──────────────────────────────────

    /// <summary>
    /// Нажатие клавиш/сочетания (Playwright-синтаксис: "Enter", "Control+a",
    /// "Shift+Tab"). Опциональный selector — сфокусировать элемент перед нажатием.
    /// </summary>
    Task<BrowserOutcome<BrowserPageInfo>> KeyAsync(
        AgentId agentId, string combo, string? selector,
        CancellationToken cancellationToken = default);

    /// <summary>Выбрать опцию в &lt;select&gt; по значению (или тексту — Playwright).</summary>
    Task<BrowserOutcome<BrowserPageInfo>> SelectAsync(
        AgentId agentId, string selector, string value,
        CancellationToken cancellationToken = default);

    /// <summary>Прокрутка колесом (дельта в пикселях; по умолчанию вниз).</summary>
    Task<BrowserOutcome<BrowserPageInfo>> ScrollAsync(
        AgentId agentId, double deltaX, double deltaY,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Поиск текста на странице (TreeWalker по текстовым нодам, cap 50):
    /// сниппеты + абсолютная Y + видимость. jump — прокрутить к первому
    /// видимому совпадению.
    /// </summary>
    Task<BrowserOutcome<IReadOnlyList<BrowserFindMatch>>> FindAsync(
        AgentId agentId, string query, bool jump,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Выполнить JS в странице (выражение или функция; промисы ожидаются).
    /// Результат: строка как есть, иначе JSON. Cap ~50 КБ.
    /// </summary>
    Task<BrowserOutcome<string>> EvaluateAsync(
        AgentId agentId, string script,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetch в контексте страницы (cookies/сессия текущейOrigin, без навигации).
    /// Возвращает «HTTP {status}\n{body}», cap ~50 КБ тела.
    /// </summary>
    Task<BrowserOutcome<string>> FetchAsync(
        AgentId agentId, string url, string method,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Забрать загрузку: если файлы уже скачиваются/скачаны (авто-перехват
    /// в помойку агента) — отдать последний; иначе ждать до timeoutMs.
    /// </summary>
    Task<BrowserOutcome<BrowserDownloadInfo>> DownloadAsync(
        AgentId agentId, int timeoutMs,
        CancellationToken cancellationToken = default);

    /// <summary>Загрузить файлы в input[type=file] (пути уже разрешены тулзой).</summary>
    Task<BrowserOutcome<BrowserPageInfo>> UploadAsync(
        AgentId agentId, string selector, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Вкладки агента: list / new (url?) / switch (index) / close (index).
    /// Popup'ы (target=_blank) привязываются автоматически и становятся активными.
    /// </summary>
    Task<BrowserOutcome<IReadOnlyList<BrowserTabInfo>>> TabsAsync(
        AgentId agentId, string action, int? index, string? url,
        CancellationToken cancellationToken = default);

    /// <summary>Последние сообщения консоли страницы (кольцевой буфер, cap 100).</summary>
    Task<BrowserOutcome<IReadOnlyList<BrowserLogEntry>>> ConsoleAsync(
        AgentId agentId, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Последние сетевые запросы (кольцевой буфер, cap 200; без тел).</summary>
    Task<BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>> NetworkAsync(
        AgentId agentId, int limit,
        CancellationToken cancellationToken = default);

    // ── Волна 3: UI-наблюдение и takeover ───────────────────────────────────

    /// <summary>Есть ли у агента живая вкладка (нода 🌐 в workspace появляется
    /// только тогда; BROWSER.md §7.1).</summary>
    bool HasPage(AgentId agentId);

    /// <summary>
    /// Ленивый спавн вкладки без операции (кнопка «открыть браузер агента»,
    /// BROWSER.md §7.2): создаёт вкладку, если у агента её нет, и возвращает
    /// её состояние. Бросает, если браузер не стартует — вызывающий показывает
    /// ошибку (оверлей/тулза).
    /// </summary>
    Task<BrowserPageInfo?> EnsurePageAsync(
        AgentId agentId, CancellationToken cancellationToken = default);

    /// <summary>Состояние вкладки (url/title) для оверлея; null — вкладки нет.</summary>
    Task<BrowserPageInfo?> GetPageInfoAsync(
        AgentId agentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// JPEG-кадр вьюпорта для стрима takeover'а (качество 10–100). Отличие от
    /// ScreenshotAsync: PNG для «глаза модели» (StageImage), JPEG — лёгкие
    /// кадры для WS-потока (~5 fps).
    /// </summary>
    Task<BrowserOutcome<byte[]>> ScreenshotFrameAsync(
        AgentId agentId, int quality, CancellationToken cancellationToken = default);

    /// <summary>
    /// Сырое mouse-событие для takeover'а: action = move/down/up, button =
    /// left/right/middle; координаты — CSS-пиксели вьюпорта.
    /// </summary>
    Task SendMouseAsync(
        AgentId agentId, string action, double x, double y, string button,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Сырое keyboard-событие для takeover'а: action = down/up, key — имя в
    /// нотации Playwright ("Enter", "Control", "a").
    /// </summary>
    Task SendKeyAsync(
        AgentId agentId, string action, string key,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Захватить вкладку человеком (takeover, BROWSER.md §6): ставит гард и
    /// фиксирует единственного владельца. false — вкладкой уже управляет
    /// другой владелец (мультипользовательский UI: первый пришёл — правит).
    /// </summary>
    bool TryBeginTakeover(AgentId agentId);

    /// <summary>Отпустить вкладку агенту (снять гард). Идемпотентно.</summary>
    void EndTakeover(AgentId agentId);

    /// <summary>
    /// Агенты с живой вкладкой (ноды 🌐 workspace, воркер детекта изменений).
    /// </summary>
    IReadOnlyCollection<AgentId> GetLiveAgents();

    /// <summary>Сколько скачиваний перехвачено с запуска (статистика дашборда).</summary>
    long DownloadsCaptured { get; }

    /// <summary>Закрыть вкладку агента (kill агента, пауза проекта). Идемпотентно.</summary>
    Task ClosePageAsync(AgentId agentId);

    /// <summary>Закрыть вкладки набора агентов (пауза проекта). Идемпотентно.</summary>
    Task ClosePagesAsync(IEnumerable<AgentId> agentIds);

    /// <summary>Остановить браузер (shutdown хоста): закрыть вкладки и контекст.</summary>
    Task ShutdownAsync();

    /// <summary>
    /// Взят ли вкладка агента под управление человеком (takeover, BROWSER.md §6).
    /// Мутящие тулзы при гарде отказывают; read-only работают. Волна 3 включает
    /// гард из WS-оверлея; механизм — здесь.
    /// </summary>
    bool IsGuarded(AgentId agentId);

    /// <summary>Установить/снять гард takeover'а (вызывается оверлеем, волна 3).</summary>
    void SetGuarded(AgentId agentId, bool guarded);

    /// <summary>
    /// События жизненного цикла вкладок (LiveHub/журнал домена подписываются
    /// в Program.cs). Исключения подписчика не должны ронять браузерные операции.
    /// </summary>
    event Action<BrowserHubEvent>? Changed;
}