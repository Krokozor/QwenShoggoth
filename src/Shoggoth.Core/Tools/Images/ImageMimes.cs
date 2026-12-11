namespace Shoggoth.Core.Tools.Images;

/// <summary>
/// Расширение файла → MIME картинки (whitelist MULTIMODAL: png/jpeg/gif/webp).
/// Общий для load_image (TOOL_EXPANSION волна E) и send_to_agent (MULTIMODAL
/// волна 3) — один источник правды, чтобы вложения двух тулз не разъезжались.
/// </summary>
public static class ImageMimes
{
    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
    };

    /// <summary>MIME по расширению пути. false — расширение не картинка.</summary>
    public static bool TryGet(string path, out string mime) =>
        ByExtension.TryGetValue(Path.GetExtension(path), out mime!);
}