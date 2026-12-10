using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Политика доступа тулз к профилям (DESIGN.md §16.14): DeniedTools — чёрный
/// список (применяется ПЕРЕД белым), AllowedTools — белый список (пуст = все).
/// Терминальные тулзы — примитивы коммуникации: AllowedTools их не фильтрует,
/// только DeniedTools.
/// </summary>
public static class ToolPolicy
{
    /// <summary>Разрешена ли тулза реестра профилю?</summary>
    public static bool IsRegistryAllowed(AgentProfile profile, string toolName)
    {
        if (profile.DeniedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return profile.AllowedTools.Count == 0
               || profile.AllowedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Разрешена ли терминальная тулза профилю?</summary>
    public static bool IsTerminalAllowed(AgentProfile profile, string toolName) =>
        !profile.DeniedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase);
}