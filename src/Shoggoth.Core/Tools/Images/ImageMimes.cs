namespace Shoggoth.Core.Tools.Images;

/// <summary>
/// Расширение файла → MIME картинки и whitelist MULTIMODAL (png/jpeg/gif/webp).
/// Единый источник правды для load_image (TOOL_EXPANSION волна E), send_to_agent
/// (MULTIMODAL волна 3), upload-эндпоинта Host и рендера markdown-картинок в чате —
/// чтобы списки вложений тулз и UI не разъезжались. Рантайм-whitelist
/// переопределяется конфигом (MultimodalOptions.AllowedMimeTypes, config/tools.json);
/// дефолт кода — <see cref="DefaultAllowedMimeTypes"/> (производный от карты ниже).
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

    /// <summary>Дефолтный whitelist MIME-картинок (distinct значения карты выше).</summary>
    public static IReadOnlyList<string> DefaultAllowedMimeTypes { get; } =
        ByExtension.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Обратная карта mime → расширение (именование загрузок UI). Первое
    // расширение побеждает: .jpg раньше .jpeg, поэтому jpeg → .jpg.
    private static readonly Dictionary<string, string> ByMime = BuildByMime();

    private static Dictionary<string, string> BuildByMime()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ext, mime) in ByExtension)
        {
            map.TryAdd(mime, ext);
        }

        return map;
    }

    /// <summary>Расширение (с точкой) для MIME; fallback — для неизвестного типа.</summary>
    public static string ExtensionFor(string mime, string fallback = ".png") =>
        ByMime.GetValueOrDefault(mime, fallback);

    /// <summary>
    /// MIME проходит whitelist? "image/jpg" — легаси-алиас "image/jpeg".
    /// allowed — список для проверки (дефолт — <see cref="DefaultAllowedMimeTypes"/>).
    /// </summary>
    public static bool IsAllowed(string mime, IEnumerable<string>? allowed = null)
    {
        var normalized = mime.Equals("image/jpg", StringComparison.OrdinalIgnoreCase)
            ? "image/jpeg"
            : mime;
        return (allowed ?? DefaultAllowedMimeTypes).Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }
}
