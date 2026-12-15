namespace Shoggoth.Core.Browser;

/// <summary>
/// Id ноды браузера агента на канвасе /workspace (BROWSER.md §7.1):
/// «browser-{agentId}». Единственный источник конвенции — её используют обе
/// стороны: рантайм (AgentSupervisor пишет потоки браузерных тулзов в
/// AgentLinkTracker, чтобы щупальце «агент↔браузер» дёргалось на вызов и на
/// ответ) и UI (Workspace.razor строит ноду, BrowserNode рендерит data-flow-in).
/// Разъезд конвенции между writer'ом и рендерером молча сломал бы анимацию.
/// </summary>
public static class BrowserNodeIds
{
    /// <summary>Префикс id ноды браузера (совпадает с data-agent-id на канвасе).</summary>
    public const string Prefix = "browser-";

    /// <summary>Id ноды браузера для агента: «browser-{agentId}».</summary>
    public static string For(string agentId) => Prefix + agentId;
}