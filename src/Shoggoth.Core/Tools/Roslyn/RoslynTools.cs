using Microsoft.CodeAnalysis;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Roslyn-тулзы для анализа и рефакторинга C#-кода (ROSLYN.md волна 2).
/// Полка ToolGroup.Roslyn — активируется через activate_shelf/deactivate_shelf.
/// </summary>
public static class RoslynTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        RoslynService roslynService,
        ToolLimitsOptions limits)
    {
        registry.Register(new RoslynDiagnosticsTool(roslynService, limits));
        // TODO: волна 2 — остальные тулзы
        // registry.Register(new RoslynRenameTool(roslynService, limits));
        // registry.Register(new RoslynFindReferencesTool(roslynService, limits));
        // registry.Register(new RoslynExtractMethodTool(roslynService, limits));
    }
}

/// <summary>
/// Диагностика: ошибки и предупреждения в файле или проекте.
/// </summary>
[Tool(ToolNames.RoslynDiagnostics,
    "Get compiler diagnostics (errors, warnings) for a C# file or project. " +
    "Provide filePath for single file diagnostics, or omit for entire project.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynDiagnosticsTool : ITool
{
    public sealed class Args
    {
        [ToolParameter("Path to C# file for diagnostics. Omit for entire project.")]
        public string? FilePath { get; set; }
    }

    private readonly RoslynService _roslyn;
    private readonly ToolLimitsOptions _limits;

    public RoslynDiagnosticsTool(RoslynService roslyn, ToolLimitsOptions limits)
    {
        _roslyn = roslyn;
        _limits = limits;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynDiagnosticsTool>();

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);

        try
        {
            var solution = await _roslyn.GetSolutionAsync(cancellationToken);
            
            // Если указан файл — диагностика только для него
            if (!string.IsNullOrWhiteSpace(args.FilePath))
            {
                var fullPath = Path.GetFullPath(args.FilePath);
                
                // Находим проект, содержащий этот файл
                Project? targetProject = null;
                foreach (var project in solution.Projects)
                {
                    foreach (var doc in project.Documents)
                    {
                        if (doc.FilePath != null && 
                            Path.GetFullPath(doc.FilePath).Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            targetProject = project;
                            break;
                        }
                    }
                    if (targetProject != null) break;
                }

                if (targetProject == null)
                {
                    return $"Error: файл не найден в решении: {args.FilePath}";
                }

                var compilation = await targetProject.GetCompilationAsync(cancellationToken);
                if (compilation == null)
                {
                    return $"Error: не удалось скомпилировать проект для {args.FilePath}";
                }

                // Фильтруем диагностику только по этому файлу
                var fileDiagnostics = compilation.GetDiagnostics(cancellationToken)
                    .Where(d => d.Location.SourceTree?.FilePath != null &&
                                Path.GetFullPath(d.Location.SourceTree.FilePath).Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                return FormatDiagnostics(fileDiagnostics, args.FilePath);
            }
            else
            {
                // Вся solution — только ошибки (предупреждений может быть тысячи)
                var errors = new List<Diagnostic>();
                foreach (var project in solution.Projects)
                {
                    var compilation = await project.GetCompilationAsync(cancellationToken);
                    if (compilation != null)
                    {
                        errors.AddRange(compilation.GetDiagnostics(cancellationToken)
                            .Where(d => d.Severity == DiagnosticSeverity.Error));
                    }
                }

                if (errors.Count == 0)
                {
                    return "Ошибок компиляции не найдено.";
                }

                return FormatDiagnostics(errors, "проект");
            }
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    private static string FormatDiagnostics(IEnumerable<Diagnostic> diagnostics, string target)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Диагностика для: {target}");
        sb.AppendLine();

        foreach (var diag in diagnostics.Take(50)) // Ограничение на 50 штук
        {
            var severity = diag.Severity switch
            {
                DiagnosticSeverity.Error => "ERROR",
                DiagnosticSeverity.Warning => "WARNING",
                _ => "INFO"
            };
            
            var location = diag.Location;
            var file = location.SourceTree?.FilePath ?? "unknown";
            var line = location.GetLineSpan().StartLinePosition.Line + 1;
            var col = location.GetLineSpan().StartLinePosition.Character + 1;

            sb.AppendLine($"[{severity}] {file}({line},{col}): {diag.Id}");
            sb.AppendLine($"  {diag.GetMessage()}");
            sb.AppendLine();
        }

        if (diagnostics.Count() > 50)
        {
            sb.AppendLine($"... и ещё {diagnostics.Count() - 50} элементов.");
        }

        return sb.ToString();
    }
}