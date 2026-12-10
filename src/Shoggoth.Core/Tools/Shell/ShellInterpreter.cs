namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Интерпретатор shell/pty-тулз (DESIGN.md §18). Wire-формат в аргументах тулзы —
/// "cmd" | "powershell" (enum в JSON-схеме); парсится НА ГРАНИЦЕ тулзы, сервисы
/// получают enum — сравнения строк в телах не нужны.
/// </summary>
public enum ShellInterpreter
{
    Cmd,
    PowerShell,
}

/// <summary>
/// Разбор интерпретатора из аргументов тулзы. Пустое/отсутствующее значение —
/// Cmd (дефолт схемы). Неизвестное — false: тулза рапортует Error, а не
/// подменяет молча cmd (честность провалов, §16.6).
/// </summary>
public static class ShellInterpreters
{
    public static bool TryParse(string? text, out ShellInterpreter interpreter)
    {
        interpreter = ShellInterpreter.Cmd;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var normalized = text.Trim();
        if (string.Equals(normalized, "cmd", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(normalized, "powershell", StringComparison.OrdinalIgnoreCase))
        {
            interpreter = ShellInterpreter.PowerShell;
            return true;
        }

        return false;
    }
}