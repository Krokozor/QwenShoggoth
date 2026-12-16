using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shoggoth.Core.Notifications;

/// <summary>Важность нотификации (NOTIFICATIONS.md). Wire-формат — строка
/// («info»/«success»/«warning»/«error») в снапшоте; порядок объявления =
/// возрастание критичности.</summary>
public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>Одна нотификация: источник / важность / цвет / содержание
/// (NOTIFICATIONS.md). <see cref="Id"/> монотонен (ключи/дедуп в UI),
/// <see cref="Color"/> — ярный цвет «#rrggbb» или null (тогда UI берёт цвет
/// важности), <see cref="Link"/> — опциональный переход.</summary>
public sealed record NotificationItem(
    long Id,
    string Source,
    NotificationSeverity Severity,
    string? Color,
    string Text,
    DateTimeOffset Ts,
    string? Link);

/// <summary>
/// Глобальный сервис нотификаций (NOTIFICATIONS.md): host-синглтон, кольцевой
/// буфер, потокобезопасный. Продюсеры (ходы агентов, фоновые джобы, detach-
/// процессы, системные события) зовут <see cref="Post"/> из ЛЮБОГО потока;
/// UI (<c>NotificationPanel</c>) подписывается на <see cref="Changed"/>.
///
/// Многопоточность: один <c>lock</c> на буфер; <see cref="Items"/> отдаёт
/// снимок-копию под локом; <see cref="Changed"/> дёргается ПОСЛЕ выхода из
/// лока (подписчик не блокируется, реентранси нет) — тот же паттерн, что у
/// <c>AttentionService</c>. <see cref="Post"/> не ждёт UI и не делает тяжёлого
/// IO: снапшот-запись best-effort и быстрая (см. <see cref="Save"/>).
///
/// Персистентность: буфер снапшотится в файл (<see cref="SnapshotPath"/>),
/// при старте хоста восстанавливается — юзер может закрыть приложение и
/// вернуться туда же, где остановился. Запись атомарная (temp + move),
/// best-effort: сбой — лог (<see cref="OnError"/>) и продолжаем.
/// </summary>
public sealed class NotificationService
{
    /// <summary>Размер кольцевого буфера: хвост, а не архив (как у
    /// <c>AttentionService</c>). Панель показывает не больше
    /// <c>UiPrefs.NotificationsMax</c> — это отдельная, клиентская величина.</summary>
    public const int Cap = 100;

    private static readonly JsonSerializerOptions SnapshotJson = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly object _saveGate = new();
    private readonly List<NotificationItem> _items = [];
    private long _seq;

    /// <summary>Путь снапшота (data/notifications.json). null — персистентность
    /// выключена (тесты, дефолты). Ставится композиционным корнем до <see cref="Restore"/>.</summary>
    public string? SnapshotPath { get; set; }

    /// <summary>Диагностика сбоя снапшота (лог хоста). Опционально.</summary>
    public Action<string>? OnError { get; set; }

    /// <summary>Подписчики (UI) — на изменение буфера. Дёргается вне лока;
    /// исключение подписчика не пробрасывается продюсеру (лог в <see cref="OnError"/>).</summary>
    public event Action? Changed;

    /// <summary>Снимок буфера (старые → новые). Копия под локом — продюсер не
    /// может мутировать то, что читает UI.</summary>
    public IReadOnlyList<NotificationItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }

    /// <summary>Записать нотификацию (потокобезопасно, fire-and-forget).
    /// <paramref name="color"/> — «#rrggbb» или null; <paramref name="link"/> —
    /// опциональный переход. Кладёт в хвост, вытесняет старшее при переполнении.</summary>
    public void Post(string source, NotificationSeverity severity, string text,
        string? color = null, string? link = null)
    {
        lock (_gate)
        {
            _items.Add(new NotificationItem(
                Interlocked.Increment(ref _seq),
                source,
                severity,
                color,
                text,
                DateTimeOffset.UtcNow,
                link));
            if (_items.Count > Cap)
            {
                _items.RemoveAt(0);
            }
        }

        RaiseChanged();
        Save();
    }

    /// <summary>Очистить буфер (потокобезопасно). Гасит ленту для всех
    /// наблюдателей (буфер один на всех).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
        }

        RaiseChanged();
        Save();
    }

    /// <summary>Дёргает <see cref="Changed"/> вне лока. Исключение подписчика
    /// (например, InvokeAsync по мёртвому circuit — гонка с Dispose) НЕ
    /// пробрасывается продюсеру: контракт сервиса — «нотификация не роняет
    /// продюсера»; сбой логируется в <see cref="OnError"/>.</summary>
    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                ReportError($"notifications: subscriber failed: {ex.Message}");
            }
        }
    }

    private void ReportError(string message)
    {
        try
        {
            OnError?.Invoke(message);
        }
        catch
        {
            // Логгер ошибок не должен ронять продюсера нотификаций.
        }
    }

    /// <summary>Восстановить буфер из снапшота при старте. Битый/пустой файл →
    /// пустой буфер (политика конфигов хоста). Событие <see cref="Changed"/> не
    /// поднимаем — подписчиков ещё нет (как у <c>AttentionService.Restore</c>).</summary>
    public void Restore()
    {
        if (SnapshotPath is null || !File.Exists(SnapshotPath))
        {
            return;
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<NotificationItem>>(
                File.ReadAllText(SnapshotPath), SnapshotJson);
            if (items is null)
            {
                return;
            }

            lock (_gate)
            {
                _items.Clear();
                // Null-элементы (битый, но валидный JSON, напр. [null]) — не
                // добавляем: иначе буфер отравлен, а Max(i => i.Id) ниже
                // бросает уже после Clear (полупустой буфер вместо отката).
                foreach (var item in items.TakeLast(Cap))
                {
                    if (item is not null)
                    {
                        _items.Add(item);
                    }
                }

                // Следующий Id — выше максимального восстановленного (монотонность).
                _seq = _items.Count > 0 ? _items.Max(i => i.Id) : 0;
            }
        }
        catch (Exception ex)
        {
            ReportError($"notifications: restore failed: {ex.Message}");
        }
    }

    /// <summary>Сохранить буфер в снапшот (атомарно: temp + move). Best-effort:
    /// сбой — лог в <see cref="OnError"/>, исключения наружу не выпускаем
    /// (нотификация не роняет продюсера). Вызывается из <see cref="Post"/>/
    /// <see cref="Clear"/>; публичный — для сброса на shutdown и в тестах.
    /// Запись сериализована <see cref="_saveGate"/>: параллельные Post не пишут
    /// в один temp-файл (иначе IOException/перемешанный контент — «атомарность»
    /// temp+move держалась бы только на одном потоке).</summary>
    public void Save()
    {
        if (SnapshotPath is null)
        {
            return;
        }

        lock (_saveGate)
        {
            try
            {
                List<NotificationItem> snapshot;
                lock (_gate)
                {
                    snapshot = [.. _items];
                }

                var directory = Path.GetDirectoryName(SnapshotPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var temp = SnapshotPath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, SnapshotJson));
                File.Move(temp, SnapshotPath, overwrite: true);
            }
            catch (Exception ex)
            {
                ReportError($"notifications: save failed: {ex.Message}");
            }
        }
    }
}