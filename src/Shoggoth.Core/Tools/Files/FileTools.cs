namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Регистрация файловых тулз (DESIGN.md §18): руки агента. Без них агент
/// может читать git-состояние, но не может ни прочитать код, ни изменить его.
/// Лимиты — общий мутабельный синглтон (правка из UI действует немедленно).
/// </summary>
public static class FileTools
{
    public static void RegisterAll(InMemoryToolRegistry registry, ToolLimitsOptions limits)
    {
        registry.Register(new ReadFileTool(limits));
        registry.Register(new WriteFileTool());
        registry.Register(new EditFileTool(limits));
        registry.Register(new GrepTool(limits));
    }
}