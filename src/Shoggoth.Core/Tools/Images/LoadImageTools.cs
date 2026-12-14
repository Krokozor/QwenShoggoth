using Shoggoth.Core.Chat;

namespace Shoggoth.Core.Tools.Images;

/// <summary>
/// Регистрация image-тулз (TOOL_EXPANSION волна E). Лимиты картинок —
/// MultimodalOptions (общий с загрузками человека и send_to_agent) +
/// ToolLimitsOptions.LoadImage (кап за вызов, config/tools.json).
/// </summary>
public static class LoadImageTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        MultimodalOptions multimodal,
        ToolLimitsOptions limits)
    {
        registry.Register(new LoadImageTool(multimodal, limits));
    }
}
