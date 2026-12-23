namespace Shoggoth.Core.Browser;

/// <summary>
/// Конфигурация браузер-подсистемы (config/browser.json, BROWSER.md §4.5).
/// Глобальная на всё приложение: один профиль/браузер (решение владельца
/// 2026-12-12, BROWSER.md §1.2) — куки и сессии общие для всех агентов всех
/// проектов («залогинься один раз — пользуются все»).
/// </summary>
public sealed class BrowserConfig
{
    /// <summary>Фича включена: false — browser-тулзы не регистрируются, браузер не стартует.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Headed по умолчанию (решение владельца 2026-12-12, BROWSER.md §1.9):
    /// отпечаток настоящего браузера — цель «притворяться человеком» и пройти
    /// антиботы; headless палится чаще. Опция для серверов без десктопа.
    /// </summary>
    public bool Headless { get; set; }

    /// <summary>
    /// Канал браузера: null — bundled Chromium (скачивается один раз);
    /// "msedge"/"chrome" — системный браузер (ноль скачивания).
    /// </summary>
    public string? Channel { get; set; }

    /// <summary>Путь к исполняемому файлу браузера (переопределяет channel).</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>
    /// user-data-dir (куки/localStorage «прогретого» профиля). Относительный —
    /// от data-каталога хоста; абсолютный — как есть. Переживает рестарты
    /// (BROWSER.md §4.1): сессии не слетают.
    /// </summary>
    public string UserDataDir { get; set; } = "browser-profile";

    public int ViewportWidth { get; set; } = 1280;

    public int ViewportHeight { get; set; } = 800;

    /// <summary>
    /// Idle-таймаут страниц (минуты); 0 — выключен (решение владельца
    /// 2026-12-12, BROWSER.md §1.11: в настройки вынесем, если начнём копить
    /// забытые вкладки).
    /// </summary>
    public int PageIdleTimeoutMinutes { get; set; }

    /// <summary>Ресурс-гард: максимум одновременных страниц (волна 2 — LRU).</summary>
    public int MaxPages { get; set; } = 16;

    /// <summary>
    /// User-Agent строка (null — дефолтный Playwright). Для антибот-обхода:
    /// подмена на реальный браузерный UA (Chrome/Firefox/Safari с актуальной
    /// версии). Пример: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 ..."
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// Прокси-сервер (null — без прокси). Формат: "http://host:port",
    /// "https://host:port" или "socks5://host:port". Для обхода гео-ограничений
    /// и антибот-систем. Пример: "socks5://127.0.0.1:1080".
    /// </summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// Локаль браузера (null — системная). Для эмуляции региона: "en-US",
    /// "ru-RU", "de-DE" и т.д. Влияет на Accept-Language заголовок и
    /// форматирование дат/чисел в JS.
    /// </summary>
    public string? Locale { get; set; }

    /// <summary>
    /// Часовой пояс браузера (null — системный). IANA timezone: "America/New_York",
    /// "Europe/Moscow", "Asia/Tokyo". Влияет на Date в JS и таймстампы.
    /// </summary>
    public string? TimezoneId { get; set; }

    /// <summary>Таймаут одной браузерной операции (секунды).</summary>
    public int OperationTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Детект изменений страницы (BROWSER.md §7.4): интервал проверки в
    /// секундах (0 — выключен). Воркер снимает кадр живой вкладки, сверяет
    /// хеш с прошлым и, если страница изменилась, а агент свободен (ход не
    /// идёт), кладёт заметку в его inbox.
    /// </summary>
    public int WatchIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Кулдаун уведомлений детектора (секунды): не чаще одной заметки на
    /// агента за промежуток — защита от «страница с часом/анимацией дёргает
    /// агента каждый тик».
    /// </summary>
    public int WatchCooldownSeconds { get; set; } = 300;

    /// <summary>Параметры стрима кадров для takeover-оверлея (волна 3).</summary>
    public ScreencastOptions Screencast { get; set; } = new();

    /// <summary>Клампинг мусора из конфига (паттерн McpConfig.Sanitize).</summary>
    public void Sanitize()
    {
        // Пустой путь — профиль Chromium оказался бы в корне data-каталога.
        UserDataDir = string.IsNullOrWhiteSpace(UserDataDir)
            ? "browser-profile"
            : UserDataDir;
        ViewportWidth = Clamp(ViewportWidth, 320, 3840);
        ViewportHeight = Clamp(ViewportHeight, 240, 2160);
        PageIdleTimeoutMinutes = Math.Max(0, PageIdleTimeoutMinutes);
        MaxPages = Clamp(MaxPages, 1, 64);
        OperationTimeoutSeconds = Clamp(OperationTimeoutSeconds, 5, 300);
        WatchIntervalSeconds = Clamp(WatchIntervalSeconds, 0, 3600);
        WatchCooldownSeconds = Clamp(WatchCooldownSeconds, 0, 86400);
        // Аудит 2026-12-23 #148: явный null в JSON («screencast»:null) перекрывает
        // initializer свойства — Screencast.Sanitize() бросил бы NullReferenceException,
        // а catch в BrowserConfigStore.Load его не ловит (только Json/IO/Unauthorized)
        // → падение инициализации Host. Восстанавливаем дефолт, соседние значения
        // сохраняем.
        Screencast ??= new ScreencastOptions();
        Screencast.Sanitize();
    }

    private static int Clamp(int value, int min, int max) =>
        value < min ? min : value > max ? max : value;
}

/// <summary>
/// Параметры стрима кадров takeover-оверлея. ЗАРЕЗЕРВИРОВАНО: кадры сейчас —
/// поллинг ScreenshotAsync (качество 70, ~5 fps; Api.FramePumpAsync), опции в
/// стрим не подвязаны — применятся при тюнинге кадров/CDP-стриме (волна 3
/// отклонилась от CDP Page.startScreencast, см. BROWSER.md §9 волна 3).
/// </summary>
public sealed class ScreencastOptions
{
    public int Fps { get; set; } = 8;

    public int Quality { get; set; } = 65;

    public int MaxWidth { get; set; } = 1280;

    public void Sanitize()
    {
        Fps = Fps < 1 ? 1 : Fps > 30 ? 30 : Fps;
        Quality = Quality < 10 ? 10 : Quality > 100 ? 100 : Quality;
        MaxWidth = MaxWidth < 320 ? 320 : MaxWidth > 3840 ? 3840 : MaxWidth;
    }
}