using System.Text.RegularExpressions;
using Markdig;
using Shoggoth.Core.Tools.Images;

namespace Shoggoth.Host;

/// <summary>
/// Рендер markdown-сообщений чата агента в HTML (D-1, аудит волны 4).
///
/// Два уровня защиты:
/// 1. <c>DisableHtml()</c> — сырой HTML из ответа LLM экранируется. Важно: в Markdig
///    сырой HTML включён ПО УМОЛЧАНИЮ, и метода <c>UseHtml</c> в API нет — выключается
///    он именно <c>DisableHtml()</c> (метод расширения).
/// 2. Санитизация ссылок — <c>DisableHtml</c> не трогает markdown-ссылки с
///    <c>javascript:</c>/<c>data:</c>-схемами, поэтому href/src с недопустимой схемой
///    гасятся в <c>#</c>. Разбор тегов регуляркой безопасен: Markdig процент-кодирует
///    <c>"</c> и <c>&gt;</c> внутри значений атрибутов, а сырого HTML в выводе уже нет.
/// </summary>
public static partial class AgentMarkdown
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder()
            .DisableHtml()
            .UseSoftlineBreakAsHardlineBreak()
            .Build();

    // Тег целиком: `<a href="..." title="...">`. Сырой HTML в выводе исключён
    // (DisableHtml), поэтому вложенных «>» в значениях атрибутов не бывает.
    [GeneratedRegex("<[a-zA-Z][^>]*>")]
    private static partial Regex TagRegex();

    // Атрибуты со схемой-несущим URL. Markdig всегда печатает значения в двойных
    // кавычках и экранирует кавычки внутри значения (%22), так что разбор однозначен.
    [GeneratedRegex("(href|src)=\"([^\"]*)\"")]
    private static partial Regex UrlAttributeRegex();

    public static string Render(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var html = Markdown.ToHtml(text, Pipeline);
        return TagRegex().Replace(html, match =>
            UrlAttributeRegex().Replace(match.Value, SanitizeAttribute));
    }

    private static string SanitizeAttribute(Match match)
    {
        var name = match.Groups[1].Value;
        var url = match.Groups[2].Value;
        return IsAllowedUrl(url, isSrc: name == "src") ? match.Value : $"{name}=\"#\"";
    }

    /// <summary>
    /// Разрешены: http/https/mailto (href); http/https и data:image/&lt;mime из
    /// whitelist картинок&gt; (src); относительные URL (без схемы). Whitelist —
    /// <see cref="ImageMimes"/> (единый источник с загрузками и тулзами;
    /// «image/jpg» — легаси-алиас jpeg). Браузерные трюки (регистр, ведущие/
    /// хвостовые пробелы, control-символы внутри схемы) вычищаются до проверки.
    /// </summary>
    private static bool IsAllowedUrl(string url, bool isSrc)
    {
        // Браузеры игнорируют leading/trailing whitespace и вырезают табы/переводы
        // строк внутри URL — вычищаем control-символы по той же причине.
        var cleaned = new string(url.Where(c => !char.IsControl(c)).ToArray()).Trim();

        var colon = cleaned.IndexOf(':');
        if (colon < 0)
        {
            return true; // относительный URL — схемы нет
        }

        // Схема действительна, только если двоеточие встречается до первого / ? #
        // (иначе это относительный путь вида «folder:name»).
        var separator = cleaned.IndexOfAny(['/', '?', '#']);
        if (separator >= 0 && separator < colon)
        {
            return true;
        }

        var scheme = cleaned[..colon].ToLowerInvariant();
        if (scheme is "http" or "https" or "mailto")
        {
            return true;
        }

        if (isSrc && scheme == "data")
        {
            var rest = cleaned[(colon + 1)..];
            var semicolon = rest.IndexOf(';');
            var mime = (semicolon >= 0 ? rest[..semicolon] : rest).ToLowerInvariant();
            return ImageMimes.IsAllowed(mime);
        }

        return false;
    }
}
