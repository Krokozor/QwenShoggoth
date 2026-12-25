using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Группа (полка) инструментов — TOOL_SHELVES.md. Core всегда в промпте;
/// именованные группы рекламируются только когда полка активна у агента
/// (AgentSession.ActiveShelves, state.json). Членство compile-time: полки —
/// встроенные тулзы, рекомпиляция ядра приемлема (решение владельца
/// 2026-12-12); внешние полки/адаптеры (аналог QCP) — отдельный брейншторм.
///
/// Новая полка = строка здесь + строка в <see cref="ShelfCatalog.Descriptions"/>.
/// </summary>
public enum ToolGroup
{
    /// <summary>Базовый набор: всегда в промпте.</summary>
    Core = 0,

    /// <summary>
    /// Браузер (Playwright, BROWSER.md): navigate/click/type/screenshot/extract
    /// и полный набор browser_* — жилец полки приехал (BROWSER.md волна 2).
    /// </summary>
    Browser = 1,

    /// <summary>
    /// Roslyn (CodeAnalysis): диагностика, переименование, поиск ссылок — для
    /// анализа и рефакторинга C#-кода. Активируется при работе с проектами.
    /// </summary>
    Roslyn = 2,
}

/// <summary>
/// Каталог полок: группа → однострочное описание («что делает, когда activировать»).
/// Источник для описаний activate_shelf/deactivate_shelf и валидации имён из
/// состояния/профлей. Статичен (код) — полки встроенные (TOOL_SHELVES §3.2).
/// </summary>
public static class ShelfCatalog
{
    public static IReadOnlyDictionary<ToolGroup, string> Descriptions { get; } =
        new Dictionary<ToolGroup, string>
        {
            [ToolGroup.Browser] =
                "web pages via Playwright: navigation, clicks, typing, screenshots, text " +
                "extraction. Activate when you need to work with sites like a human " +
                "(logins, forms, 'seeing' pages with your eyes).",
            [ToolGroup.Roslyn] =
                "C# code analysis and refactoring via Roslyn: symbol search, go-to-definition, " +
                "outline, class map, references, callers, unused usings, diagnostics, safe rename, " +
                "move type, reference-count report; track external projects/worktrees (roslyn_track). " +
                "Activate when you need to analyze or refactor C# code in the harness solution or a " +
                "tracked project.",
        };

    /// <summary>Группа — реальная полка (не Core и описана в каталоге)?</summary>
    public static bool IsShelf(ToolGroup group) =>
        group != ToolGroup.Core && Descriptions.ContainsKey(group);

    /// <summary>
    /// Разобрать имя полки (регистронезависимо). Неизвестное/Core/пустое → false.
    /// </summary>
    public static bool TryParse(string? name, out ToolGroup group)
    {
        group = ToolGroup.Core;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (!Enum.TryParse<ToolGroup>(name.Trim(), ignoreCase: true, out var parsed) || !IsShelf(parsed))
        {
            return false;
        }

        group = parsed;
        return true;
    }

    /// <summary>
    /// Нормализовать список имён полок из внешнего источника (профиль/state):
    /// только известные, без дублей, отсортированы (детерминированный state.json).
    /// Неизвестные/битые имена игнорируются (QP-паттерн: битый JSON → пустой набор).
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? names)
    {
        var result = new List<string>();
        foreach (var name in names ?? [])
        {
            if (!TryParse(name, out var group))
            {
                continue;
            }

            var canonical = group.ToString();
            if (!result.Contains(canonical, StringComparer.Ordinal))
            {
                result.Add(canonical);
            }
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// Рекламировать ли тулзу агенту: Core (Group=null) — всегда; сгруппированная —
    /// только при активной полке. Инвариант «рекламируется = разрешено» (DESIGN.md
    /// §16.6): гейт исполнения в AgentLoop проверяет то же самое.
    /// </summary>
    public static bool IsAdvertised(ToolDefinition definition, IReadOnlyCollection<string> activeShelves) =>
        definition.Group is null
        || activeShelves.Contains(definition.Group.Value.ToString(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Список полок для описаний тулз активации («available: browser - ...»).</summary>
    public static string RenderAvailable() =>
        Descriptions.Count == 0
            ? "no shelves defined"
            : string.Join("; ", Descriptions
                .OrderBy(pair => pair.Key)
                .Select(pair => $"{char.ToLowerInvariant(pair.Key.ToString()[0])}{pair.Key.ToString()[1..]} - {pair.Value}"));
}

/// <summary>
/// Результат активации/деактивации полки (аналог QP ShelfResult). Возвращается
/// супервайзером (единая точка мутации — туда в волне 3 вставляется pending
/// staged-деактивации).
/// </summary>
public enum ShelfResult
{
    /// <summary>Полка активирована: тулзы группы сразу в промпте (mid-turn refresh цикла).</summary>
    Activated,

    /// <summary>Полка уже активна — ничего не изменилось.</summary>
    AlreadyActive,

    /// <summary>Полка деактивирована (staged): тулзы выйдут из промпта при ближайшей естественной смене промпта.</summary>
    Deactivated,

    /// <summary>Полка не активна — деактивировать нечего.</summary>
    NotActive,

    /// <summary>
    /// Зарезервировано под волну 3 (staged-деактивация): пере-активация отменяет
    /// отложенное снятие. В волне 1 не возвращается.
    /// </summary>
    Reactivated,
}