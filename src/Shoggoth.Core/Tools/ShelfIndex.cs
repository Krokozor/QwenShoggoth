using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Индекс полок (групп) инструментов в системном промпте — порт
/// <c>ToolGroupIndex</c> из QwenPlayground, адаптированный под группы
/// Shoggoth (Browser/Roslyn). Динамический по состоянию: markdown-таблица
/// | group | status | description |, где description зависит от статуса —
/// · неактивная группа — «полный промпт» группы: что это, что она делает,
///   когда активировать (прозы из <see cref="ShelfCatalog.Descriptions"/>);
/// · активная группа — краткое упоминание со списком тулов группы (чтобы
///   знать, что можно выгрузить через deactivate_shelf).
/// Перед таблицей — инструкция активировать/деактивировать через тулзы.
///
/// ВАЖНО (принцип QP, решение 2026-11-05): строки — СТАТИЧЕСКИЙ контент
/// (описание системы), а не живое состояние сессии: любое изменение,
/// пересобирающее промпт работой тулов, инвалидирует KV-кеш. Живое
/// состояние выводится не здесь. Блок меняется при активации/деактивации —
/// но это та же смена промпта, что и сами тулзы (реклама тулов фильтруется
/// тем же набором активных полок).
/// </summary>
public static class ShelfIndex
{
    public static string Render(
        IReadOnlyCollection<string> activeShelves,
        IReadOnlyList<ToolDefinition> definitions,
        Agents.AgentProfile? profile = null)
    {
        var groups = Enum.GetValues<ToolGroup>()
            .Where(g => g != ToolGroup.Core)
            .OrderBy(g => g)
            .ToList();
        if (groups.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            "# Tool groups (shelves)",
            string.Empty,
            "Tool groups are collections of tools added to your prompt on demand: the core set is always " +
            "available, the groups below are not. After evaluating the task, if it requires a group's " +
            "capability, activate that group with activate_shelf — its tools join your prompt immediately " +
            "and are callable on your very next call; keep working, do not wait for another turn. " +
            "When you are done with a group, deactivate it with deactivate_shelf to free context.",
            string.Empty,
            "| group | status | description |",
            "|---|---|---|",
        };

        foreach (var group in groups)
        {
            var name = group.ToString().ToLowerInvariant();
            if (activeShelves.Contains(group.ToString(), StringComparer.OrdinalIgnoreCase))
            {
                // Инвариант «рекламируется = разрешено» (DESIGN §16.6): индекс
                // перечисляет только тулзы, доступные профилю (ToolPolicy), —
                // иначе промпт обещает тулзы, исполнение которые отклонит
                // (issue #135).
                var tools = definitions
                    .Where(d => d.Group == group
                        && (profile is null || ToolPolicy.IsRegistryAllowed(profile, d.Name)))
                    .Select(d => d.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
                lines.Add(tools.Count == 1
                    ? $"| {name} | active | its 1 tool is in your prompt: {string.Join(", ", tools)}. Deactivate with deactivate_shelf when done. |"
                    : $"| {name} | active | its {tools.Count} tools are in your prompt: {string.Join(", ", tools)}. Deactivate with deactivate_shelf when done. |");
            }
            else
            {
                var description = ShelfCatalog.Descriptions.TryGetValue(group, out var d) && d.Length > 0
                    ? d
                    : "No description. Activate with activate_shelf if the task needs this group.";
                lines.Add($"| {name} | inactive | {description} |");
            }
        }

        return string.Join('\n', lines);
    }
}
