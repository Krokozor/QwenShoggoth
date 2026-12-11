namespace Shoggoth.Core.Tools.Web;

/// <summary>
/// Регистрация web-тулз (TOOL_EXPANSION волна W). Лимиты — общий мутабельный
/// синглтон ToolLimitsOptions (правка из UI действует немедленно).
/// </summary>
public static class WebFetchTools
{
    public static void RegisterAll(InMemoryToolRegistry registry, ToolLimitsOptions limits)
    {
        registry.Register(new WebFetchTool(limits));
    }
}