namespace Shoggoth.Host.Components.Rail;

/// <summary>
/// Состояние правого релса (WORKSPACE_RAIL): один блоб в localStorage
/// (shoggoth.rail.v1). Миграция: старый shoggoth.sysdock-open (SYSTEM_DOCK) —
/// если блоба нет, а legacy-ключ равен «1», виджет «system» считается открытым.
/// </summary>
public sealed class RailState
{
    public const string StorageKey = "shoggoth.rail.v1";
    public const string LegacySysDockKey = "shoggoth.sysdock-open";

    /// <summary>Id виджета, которому соответствовал legacy-чип дока (миграция).</summary>
    public const string LegacyWidgetId = "system";

    /// <summary>Ширина в px; клампится CSS-ом (min max(220px, 18vw), max 40vw).</summary>
    public int Width { get; set; } = 264;

    /// <summary>Релс скрыт (у края остаётся вкладка восстановления).</summary>
    public bool Hidden { get; set; }

    /// <summary>Порядок виджетов по id; неизвестные id игнорируются, недостающие — в конец.</summary>
    public List<string> Order { get; set; } = [];

    /// <summary>open/close по id виджета; отсутствующие — дефолт дескриптора (DefaultOpen).</summary>
    public Dictionary<string, bool> Open { get; set; } = [];
}
