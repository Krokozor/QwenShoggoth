namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Резолв путей файловых тулз (позиция QP §16.14, принята в DESIGN.md):
/// относительный путь — от WorkDir агента и НЕ должен выходить из него
/// (path traversal отсечён); абсолютный — как есть (v1: абсолютные пути
/// не запечатаны, «рабочая папка — синтаксис коротких путей, а не граница»).
/// WorkDir нет (агент без задачи) — относительные пути невозможны,
/// абсолютные работают.
/// </summary>
public static class ToolPaths
{
    public const string NoWorkDir =
        "Error: у агента нет рабочей директории (назначь задачу или укажи абсолютный путь)";

    /// <summary>
    /// Разрешить путь аргумента. ok=false → error (текст для модели).
    /// </summary>
    public static (string? FullPath, string? Error) Resolve(
        ToolContext context,
        string? argumentPath,
        string argumentName = "path")
    {
        if (string.IsNullOrWhiteSpace(argumentPath))
        {
            return (null, $"Error: обязателен параметр '{argumentName}'");
        }

        if (Path.IsPathRooted(argumentPath))
        {
            return (Path.GetFullPath(argumentPath), null);
        }

        if (context.WorkDir is null)
        {
            return (null, NoWorkDir);
        }

        var root = NormalizeRoot(Path.GetFullPath(context.WorkDir));
        var full = Path.GetFullPath(Path.Combine(root, argumentPath));
        if (!InsideRoot(full, root))
        {
            return (null, $"Error: '{argumentPath}' вне рабочей директории агента");
        }

        return (full, null);
    }

    /// <summary>Путь для вывода: относительный от WorkDir, если внутри; иначе абсолютный.</summary>
    public static string Display(ToolContext context, string fullPath)
    {
        if (context.WorkDir is not null)
        {
            var root = NormalizeRoot(Path.GetFullPath(context.WorkDir));
            var full = Path.GetFullPath(fullPath);
            if (InsideRoot(full, root))
            {
                // Drive-root («C:») — не валидная база для GetRelativePath
                // (это «текущая директория диска C»), восстанавливаем сепаратор.
                var baseDir = root.Length == 2 && root[1] == ':'
                    ? root + Path.DirectorySeparatorChar
                    : root;
                return Path.GetRelativePath(baseDir, full);
            }
        }

        return fullPath;
    }

    /// <summary>Путь внутри корня (корень включительно), с учётом разделителей.</summary>
    private static bool InsideRoot(string full, string root)
    {
        if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // root без трейлинг-сепаратора (NormalizeRoot его снимает) — префикс
        // строим явно, иначе drive-root («V:\») дал бы двойной сепаратор «V:\\»
        // и отклонял бы все относительные пути (W5-12, волна 5).
        var prefix = root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Нормализация корня для сравнения (W5-12, волна 5): Path.GetFullPath("V:\")
    /// оставляет трейлинг-сепаратор; снимаем его у всех (в т.ч. drive-root),
    /// чтобы префикс в InsideRoot строился единообразно.
    /// </summary>
    private static string NormalizeRoot(string full) =>
        full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}