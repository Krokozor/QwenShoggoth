using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Shoggoth.Core.Roslyn;

/// <summary>
/// Общие helpers ядер <see cref="RoslynMoveTypeCore"/> и <see cref="RoslynRenameCore"/>:
/// поиск деклараций, дифф ошибок компиляции до/после и форматирование путей.
/// Раньше дублировались побайтово/почти-побайтово в обоих файлах (DRY-аудит
/// 2026-12-28, п. 1). Операции (перенос/переименование) остаются в своих
/// ядрах; здесь — только shared-инфраструктура.
/// </summary>
internal static class RoslynCoreHelpers
{
    internal static async Task<List<ISymbol>> FindDeclarationsAsync(Solution solution, string name, CancellationToken ct)
    {
        var declarations = new List<ISymbol>();
        var seen = new HashSet<string>();
        foreach (var project in solution.Projects)
        {
            foreach (var symbol in await SymbolFinder.FindDeclarationsAsync(project, name, ignoreCase: false, SymbolFilter.All, ct))
            {
                var declaration = symbol.Locations.FirstOrDefault(l => l.IsInSource);
                if (declaration is null)
                {
                    continue;
                }
                var span = declaration.GetLineSpan();
                if (!seen.Add($"{span.Path}:{span.StartLinePosition}"))
                {
                    continue;
                }
                declarations.Add(symbol);
            }
        }
        return declarations;
    }

    /// <summary>Совпадает ли декларация символа с заданным file (и, если задан, line).</summary>
    internal static bool MatchesLocation(ISymbol symbol, string? file, int? line, string root)
    {
        var declaration = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        if (declaration is null)
        {
            return false;
        }
        var span = declaration.GetLineSpan();
        if (line is not null && span.StartLinePosition.Line + 1 != line)
        {
            return false;
        }
        if (file is not null)
        {
            var expected = Path.IsPathRooted(file)
                ? file
                : Path.Combine(root, file);
            // Живой солюшен: полный путь. In-memory (тесты): относительный путь документа.
            if (!string.Equals(span.Path, expected, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(span.Path, file, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    internal static string FormatLocation(Location? location, string root)
    {
        if (location is null || !location.IsInSource)
        {
            return "—";
        }
        var span = location.GetLineSpan();
        return $"{FormatPathRaw(span.Path, root)}:{span.StartLinePosition.Line + 1}";
    }

    internal static string FormatDocumentPath(DocumentId documentId, Solution solution, string root)
    {
        var path = solution.GetDocument(documentId)?.FilePath;
        return path is null ? "<in-memory>" : FormatPathRaw(path, root);
    }

    /// <summary>Путь для отчёта: null/пусто — in-memory документ (тесты).</summary>
    internal static string FormatPathRaw(string? path, string root)
    {
        return string.IsNullOrEmpty(path)
            ? "<in-memory>"
            : LocationFormatter.Relative(path, root).Replace('\\', '/');
    }

    /// <summary>Дифф ошибок компиляции до/после по затронутым проектам.</summary>
    internal static async Task<List<string>> DiffErrorsAsync(
        Solution before, Solution after, HashSet<ProjectId> projects, string root, CancellationToken ct)
    {
        var beforeErrors = new HashSet<string>();
        var afterErrors = new List<string>();
        foreach (var projectId in projects)
        {
            var projBefore = before.GetProject(projectId);
            if (projBefore is null)
            {
                continue;
            }
            var compilationBefore = await projBefore.GetCompilationAsync(ct);
            if (compilationBefore is not null)
            {
                foreach (var diagnostic in compilationBefore.GetDiagnostics(ct))
                {
                    if (diagnostic.Severity == DiagnosticSeverity.Error)
                    {
                        beforeErrors.Add(FormatDiagnostic(diagnostic, root));
                    }
                }
            }
            var projAfter = after.GetProject(projectId);
            if (projAfter is null)
            {
                continue;
            }
            var compilationAfter = await projAfter.GetCompilationAsync(ct);
            if (compilationAfter is not null)
            {
                foreach (var diagnostic in compilationAfter.GetDiagnostics(ct))
                {
                    if (diagnostic.Severity == DiagnosticSeverity.Error)
                    {
                        afterErrors.Add(FormatDiagnostic(diagnostic, root));
                    }
                }
            }
        }
        return afterErrors.Where(e => !beforeErrors.Contains(e)).Distinct().ToList();
    }

    internal static string FormatDiagnostic(Diagnostic diagnostic, string root)
    {
        var location = diagnostic.Location.GetLineSpan();
        var path = string.IsNullOrEmpty(location.Path) ? "?" : FormatPathRaw(location.Path, root);
        return $"{diagnostic.Id}: {diagnostic.GetMessage()} ({path}:{location.StartLinePosition.Line + 1})";
    }
}
