namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Регистрация shell-тулз (DESIGN.md §18). DetachedProcessManager — синглтон:
/// OnExit прописывает Host (уведомление агенту через supervisor.Send + wake).
/// </summary>
public static class ShellTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        ToolLimitsOptions limits,
        IShellService shell,
        DetachedProcessManager detached)
    {
        registry.Register(new ShellTool(limits, shell, detached));
    }
}