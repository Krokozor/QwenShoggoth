namespace Shoggoth.Core.Board;

/// <summary>
/// Разбор статуса задачи из строк (API, аргументы тулз). Принимает и snake_case
/// ("in_progress"), и PascalCase ("InProgress") — канонический wire-формат
/// snake_case (DESIGN.md §6.1).
/// </summary>
public static class TaskStatusParser
{
    public static bool TryParse(string text, out TaskStatus status)
    {
        if (Enum.TryParse(text, ignoreCase: true, out status))
        {
            return true;
        }

        return Enum.TryParse(ToPascalCase(text), ignoreCase: true, out status);
    }

    private static string ToPascalCase(string text)
    {
        var parts = text.Split('_', '-', ' ')
            .Where(part => !string.IsNullOrEmpty(part));
        return string.Concat(parts.Select(part =>
            char.ToUpperInvariant(part[0]) + part[1..]));
    }
}