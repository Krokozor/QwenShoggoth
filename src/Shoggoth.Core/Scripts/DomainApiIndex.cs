using System.Text;
using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Push-контур discoverability домейн-API (SCRIPT_BUNDLES волна 4): компактный
/// индекс V2-поверхности в per-turn промпте (сборка: база → индекс полок →
/// домейн-API → слои L1–L3). Роль-гейт: V2-поверхность — директор/менеджер,
/// воркеру индекс не выдаётся (его V2-тулзы и так denied).
///
/// Контент СТАТИЧЕН на роль (принцип QP 2026-11-05: в промпте статический
/// контент, живое состояние — в других слоях): блок не меняется посреди
/// сессии, KV-кеш не инвалидируется. Источник сигнатур — сам тип фасада
/// (<see cref="FacadeDocs.RenderCompact"/>), рукописных копий нет.
/// </summary>
public static class DomainApiIndex
{
    public static string Render(AgentRole role)
    {
        if (role is not (AgentRole.Director or AgentRole.Manager))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine("# Domain API (V2)");
        builder.AppendLine();
        builder.AppendLine(
            "Compose management actions in code via the agents_api tool (loops, conditions, " +
            "local variables) instead of many tool calls. Full docs with descriptions: " +
            "describe_api(domain=\"agents\").");
        builder.AppendLine();
        builder.Append(FacadeDocs.RenderCompact(FacadeDocs.AgentsDomain));
        return builder.ToString();
    }
}