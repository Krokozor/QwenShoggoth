namespace Shoggoth.Core.Tools.Files;

/// <summary>
/// Перечисление файлов проекта для grep (порт QP ProjectFiles): skip-директории
/// сборки/ВК и glob-матчинг по относительному пути.
///
/// Грабля QP (записана в их журнале 2026-09-03): паттерн БЕЗ директорной части
/// («*.cs») матчит только корневой уровень — «grep include=*.cs» молча возвращал
/// пусто. Нормализуем: «имя.расширение» → «**/имя.расширение» (а «**/» в нашем
/// матчере — «ноль или больше директорий», так что корневой уровень покрыт).
///
/// Свой матчер вместо Microsoft.Extensions.FileSystemGlobbing: Core без внешних
/// зависимостей (правило слоёв DESIGN.md §3.2). Поддержка: «*» (внутри сегмента),
/// «?», «**» (сегменты целиком).
/// </summary>
internal static class ProjectFiles
{
    private static readonly string[] SkippedDirectories =
        [".git", "bin", "obj", "node_modules", ".vs", ".idea", "dist", "build"];

    public static IEnumerable<string> Enumerate(string root, string? includePattern)
    {
        var pattern = Normalize(includePattern);
        var segments = pattern?.Split('/', '\\') ?? [];

        foreach (var file in Walk(root, root, segments))
        {
            yield return file;
        }
    }

    private static string? Normalize(string? includePattern)
    {
        if (string.IsNullOrWhiteSpace(includePattern))
        {
            return null;
        }

        var pattern = includePattern.Trim();
        if (!pattern.Contains('/') && !pattern.Contains('\\') && !pattern.Contains("**"))
        {
            pattern = "**/" + pattern;
        }

        return pattern;
    }

    private static IEnumerable<string> Walk(string root, string dir, string[] patternSegments)
    {
        string[] files;
        string[] dirs;
        try
        {
            files = Directory.EnumerateFiles(dir).ToArray();
            dirs = Directory.EnumerateDirectories(dir).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Недочитываемый каталог (права, занятость) — пропускаем, не падаем.
            yield break;
        }

        foreach (var file in files)
        {
            if (Matches(root, file, patternSegments))
            {
                yield return file;
            }
        }

        foreach (var sub in dirs)
        {
            if (SkippedDirectories.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var nested in Walk(root, sub, patternSegments))
            {
                yield return nested;
            }
        }
    }

    private static bool Matches(string root, string fullPath, string[] patternSegments)
    {
        if (patternSegments.Length == 0)
        {
            return true;
        }

        var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var pathSegments = relative.Split('/');
        return Match(patternSegments, 0, pathSegments, 0);
    }

    /// <summary>Классический рекурсивный матчинг сегментов с бэктрекингом для «**».</summary>
    private static bool Match(string[] pattern, int p, string[] path, int s)
    {
        while (p < pattern.Length)
        {
            if (pattern[p] == "**")
            {
                // «**» поглощает ноль или больше сегментов; хвост паттерна пробуем
                // с каждой позиции (лениво: сначала короче).
                for (var skip = s; skip <= path.Length; skip++)
                {
                    if (Match(pattern, p + 1, path, skip))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (s >= path.Length || !MatchSegment(pattern[p], path[s]))
            {
                return false;
            }

            p++;
            s++;
        }

        return s == path.Length;
    }

    /// <summary>Wildcard-сегмент: «*» — любая последовательность, «?» — один символ.</summary>
    private static bool MatchSegment(string patternSegment, string pathSegment)
    {
        if (patternSegment.IndexOf('*') < 0 && patternSegment.IndexOf('?') < 0)
        {
            return string.Equals(patternSegment, pathSegment, StringComparison.OrdinalIgnoreCase);
        }

        // Двухуказательный матчер с бэктрекингом на последней «*».
        var p = 0;
        var t = 0;
        var starP = -1;
        var starT = 0;
        while (t < pathSegment.Length)
        {
            if (p < patternSegment.Length
                && (patternSegment[p] == '?'
                    || char.ToUpperInvariant(patternSegment[p]) == char.ToUpperInvariant(pathSegment[t])))
            {
                p++;
                t++;
            }
            else if (p < patternSegment.Length && patternSegment[p] == '*')
            {
                starP = p;
                starT = t;
                p++;
            }
            else if (starP >= 0)
            {
                starT++;
                p = starP + 1;
                t = starT;
            }
            else
            {
                return false;
            }
        }

        while (p < patternSegment.Length && patternSegment[p] == '*')
        {
            p++;
        }

        return p == patternSegment.Length;
    }
}