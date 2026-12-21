using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Состояния серверов (config/server-states.json) — ЕДИНЫЙ источник правды для
/// toggle'а «включён в маршрутизацию» (SERVER_TOGGLE) и для прямых, и для
/// гейтвеевых серверов. Раньше Enabled прямых лежал в servers.json, а гейтвеевых
/// не хранился вовсе (динамические эндпоинты рождались из снимка шлюза с
/// дефолтом true и теряли выключенность на рестарте).
///
/// Формат:
/// { "ttlDays": 7, "states": { "&lt;id&gt;": { "enabled": bool, "kind": "direct"|"gateway", "lastSeen": "..." } } }
///
/// Гейтвеевый список серверов нам не принадлежит — устройства появляются и
/// исчезают. Поэтому состояние гейтвеевого сервера живёт <c>ttlDays</c> после
/// последнего <see cref="ServerState.LastSeen"/> (когда он ещё был в снимке),
/// потом вычищается (<see cref="Prune"/>). Прямые серверы пользователь ведёт
/// сам, но TTL для них тот же — снял и вернул в течение недели, состояние
/// сохранилось.
///
/// Битый файл → пустое состояние с предупреждением (политика остальных
/// конфиг-сторов: старт хоста не роняем, конфиг пользователя не затираем молча).
/// </summary>
public static class ServerStateStore
{
    public const int DefaultTtlDays = 7;

    public static ServerStateFile Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return new ServerStateFile();
        }

        try
        {
            var file = JsonSerializer.Deserialize<ServerStateFile>(
                File.ReadAllText(path), DomainJson.Options);
            file ??= new ServerStateFile();
            file.States ??= new Dictionary<string, ServerState>(StringComparer.Ordinal);
            return file;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            warning?.Invoke($"server-states.json: {ex.Message} — состояния игнорируются");
            return new ServerStateFile();
        }
    }

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, ServerStateFile file) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(file, DomainJson.Options));

    /// <summary>
    /// Вычистить записи, которые исчезли из списка дольше, чем TTL:
    /// <c>now - LastSeen &gt; ttlDays</c>. Возвращает число вычищенных.
    /// </summary>
    public static int Prune(ServerStateFile file, DateTimeOffset now)
    {
        var ttl = TimeSpan.FromDays(Math.Max(1, file.TtlDays));
        var removed = 0;
        foreach (var id in file.States.Keys.ToList())
        {
            if (now - file.States[id].LastSeen > ttl)
            {
                file.States.Remove(id);
                removed++;
            }
        }

        return removed;
    }
}

/// <summary>Корень server-states.json.</summary>
public sealed class ServerStateFile
{
    /// <summary>Сколько дней держать состояние сервера, пропавшего из списка.</summary>
    public int TtlDays { get; set; } = ServerStateStore.DefaultTtlDays;

    /// <summary>Состояния по Id сервера (прямой и гейтвеевый в одном словаре).</summary>
    public Dictionary<string, ServerState> States { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Состояние одного сервера.</summary>
public sealed class ServerState
{
    /// <summary>Включён ли сервер в маршрутизацию (SERVER_TOGGLE). Дефолт true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Сорт сервера: "direct" (из servers.json) или "gateway" (из снимка шлюза).</summary>
    public string Kind { get; set; } = ServerKind.Direct;

    /// <summary>
    /// Когда сервер последний раз был замечен (старте / почасовом обновлении /
    /// переходе в онлайн). Отсчёт TTL вычистки — от него.
    /// </summary>
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Имена сортов серверов в server-states.json.</summary>
public static class ServerKind
{
    public const string Direct = "direct";
    public const string Gateway = "gateway";
}