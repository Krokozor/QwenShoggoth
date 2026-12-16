namespace Shoggoth.Core.Slots;

/// <summary>
/// Глобальные приоритеты серверов (SERVER_PREFERENCE): упорядоченный список
/// Id endpoint'ов, порядок = приоритет; пусто — авто (глобальный Priority +
/// свободные слоты). Низ цепочки «нода → профиль → глобал → авто»: если на
/// уровне ноды/профиля стоит «авто», применяется этот список; если и он пуст —
/// текущее авто-поведение. Персистится в config/server-preference.json.
/// </summary>
public sealed class ServerPreferenceOptions
{
    public List<string> AllowedEndpoints { get; set; } = [];
}