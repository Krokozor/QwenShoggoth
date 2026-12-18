using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Резолв путей Roslyn-тулз (аналог QP context.ProjectRoot): относительный путь
/// резолвится от корня солюшена (директория файла проекта — Shoggoth.slnx),
/// абсолютный — как есть. Вывод — относительный от корня солюшена.
///
/// Тулзы анализируют домашний солюшен (ROSLYN.md «Скоуп: только домашний
/// солюшен»), поэтому пути привязаны к его корню, а не к WorkDir агента:
/// файл вне солюшена тулза всё равно не найдёт.
/// </summary>
internal static class RoslynToolPaths
{
    public static string Root(RoslynService roslyn) =>
        Path.GetDirectoryName(roslyn.ProjectFile) ?? AppContext.BaseDirectory;

    /// <summary>Резолв входного пути (чтение/анализ). ok=false → error-текст для модели.</summary>
    public static (string? FullPath, string? Error) Resolve(
        RoslynService roslyn, string? path, string argumentName = "path")
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, $"Error: обязателен параметр '{argumentName}'");
        }

        var full = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(Root(roslyn), path));
        return (full, null);
    }

    /// <summary>
    /// Резолв цели ЗАПИСИ (новый файл move_type): обязана быть внутри корня
    /// солюшена — path traversal отсечён (тулза пишет на диск).
    /// </summary>
    public static (string? FullPath, string? Error) ResolveInside(
        RoslynService roslyn, string? path, string argumentName)
    {
        var (full, error) = Resolve(roslyn, path, argumentName);
        if (full is null)
        {
            return (null, error);
        }

        var root = Path.GetFullPath(Root(roslyn))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = root + Path.DirectorySeparatorChar;
        // OS-зависимое сравнение (паттерн RoslynService.IsUnderDirectory): на
        // ФС с учётом регистра OrdinalIgnoreCase пустил бы «/root/../Root/x»
        // (нормализуется в /Root/x) как «внутри» /root/ — дыра в path-traversal.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison))
        {
            return (null, $"Error: '{path}' вне корня солюшена — записывать можно только внутрь него");
        }
        return (full, null);
    }

    /// <summary>Путь для вывода: относительный от корня солюшена, иначе абсолютный.</summary>
    public static string Display(RoslynService roslyn, string fullPath) =>
        LocationFormatter.Relative(fullPath, Root(roslyn));
}