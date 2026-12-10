namespace Shoggoth.Host;

/// <summary>
/// Уведомления старта (D-18, аудит волны 4): битые профили/конфиги должны быть
/// видны в UI, а не только в консоли. Раньше director.json с лишней запятой
/// означал пустой UI без объяснений (автоспавн директора не срабатывал, профиль
/// молча пропускался).
/// </summary>
public sealed class StartupNotices
{
    private readonly List<string> _notices = [];
    private readonly object _gate = new();

    public IReadOnlyList<string> Notices
    {
        get { lock (_gate) return _notices.ToList(); }
    }

    public void Add(string notice)
    {
        lock (_gate)
        {
            if (!_notices.Contains(notice, StringComparer.Ordinal))
            {
                _notices.Add(notice);
            }
        }
    }
}
