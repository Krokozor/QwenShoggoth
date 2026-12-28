namespace Shoggoth.Core.IO;

/// <summary>
/// Единая обрезка строки с «…» (DRY-аудит 2026-12-28, п. 4): раньше
/// формула <c>text.Length &lt;= max ? text : text[..max] + "…"</c> копировалась
/// в 15 местах (включая трижды в одном файле). Пустой/null → <c>""</c>.
/// </summary>
public static class TextTruncate
{
    public static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "…";
}
