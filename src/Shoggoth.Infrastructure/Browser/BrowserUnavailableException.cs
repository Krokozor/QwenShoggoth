namespace Shoggoth.Infrastructure.Browser;

/// <summary>
/// Браузер недоступен: bundled Chromium не установлен и фолбэк на системный
/// браузер не сработал (или юзер явно задал channel/executablePath, которых
/// нет). Текст сообщения — для агента и юзера: что делать (лаунчер → Внешние
/// ресурсы → Установить Chromium; либо channel/executablePath в
/// config/browser.json). Отличается от прочих сбоев запуска тем, что
/// EnsureContextAsync НЕ делает retry с зачисткой сирот (профиль ни при чём).
/// </summary>
public sealed class BrowserUnavailableException : Exception
{
    public BrowserUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}