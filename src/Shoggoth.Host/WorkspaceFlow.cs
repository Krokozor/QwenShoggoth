using Shoggoth.Core.Runtime;

namespace Shoggoth.Host;

/// <summary>
/// Форматирование `data-flow-in` ноды — рёбра-потоки «кто писал в эту
/// ноду» (CHAT_STYLE_EDGES волна 4). Формат "fromId:epochMs,...":
/// свежесть («пульс») считает workspace.js по своим часам, атрибут не
/// протухает между перерисовками .NET. Вынесено из Rebuild() в
/// Workspace.razor (Фаза 0 WORKSPACE_DECOMPOSE): пять одинаковых
/// LINQ-циклов по Supervisor.Links → один чистый метод с тестами.
/// </summary>
public static class WorkspaceFlow
{
    public static string FlowInFor(IReadOnlyList<AgentLink> links, string targetId)
        => string.Join(",", links
            .Where(l => l.ToAgentId == targetId)
            .Select(l => $"{l.FromAgentId}:{l.LastAt.ToUnixTimeMilliseconds()}"));
}
