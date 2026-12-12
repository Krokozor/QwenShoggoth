namespace Shoggoth.Core.Board;

/// <summary>
/// Разбор статуса задачи из строк (API, аргументы тулз). Принимает и snake_case
/// ("in_progress"), и PascalCase ("InProgress") — канонический wire-формат
/// snake_case (DESIGN.md §6.1).
/// </summary>
public static class TaskStatusParser
{
    public static bool TryParse(string? text, out TaskStatus status)
    {
        // Enum.TryParse принимает числа и комбинации через запятую даже без [Flags].
        status = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var name = text.Trim();
        if (name.Equals("in_progress", StringComparison.OrdinalIgnoreCase)
            || name.Equals("in-progress", StringComparison.OrdinalIgnoreCase)
            || name.Equals("in progress", StringComparison.OrdinalIgnoreCase))
        {
            status = TaskStatus.InProgress;
            return true;
        }

        return name.All(char.IsLetter)
            && Enum.TryParse(name, ignoreCase: true, out status)
            && Enum.IsDefined(status);
    }
}