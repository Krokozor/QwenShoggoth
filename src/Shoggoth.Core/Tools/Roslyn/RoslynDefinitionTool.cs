using Microsoft.CodeAnalysis.FindSymbols;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Переход к определению (порт QP CSharpDefinitionTool): по файлу, номеру строки
/// и имени идентификатора на ней — где символ объявлен (kind, сигнатура,
/// file:line с диапазоном для многострочных деклараций + комментарий над ней).
/// </summary>
[Tool(ToolNames.RoslynDefinition,
    "Go to definition: given a file, a 1-based line number and the identifier name on that " +
    "line, find where the symbol is declared in the harness solution (kind, signature and " +
    "file:line — for a multi-line declaration the whole line range file:12-45 — plus the " +
    "first line of the comment above it). Paths are relative to the solution root.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynDefinitionTool : ITool
{
    public sealed class Args
    {
        [ToolParameter("File path relative to the solution root", Required = true)]
        public string Path { get; set; } = string.Empty;

        [ToolParameter("1-based line number where the identifier is used", Required = true)]
        public int Line { get; set; }

        [ToolParameter("Identifier name on that line, e.g. RoslynService", Required = true)]
        public string Name { get; set; } = string.Empty;
    }

    private readonly RoslynToolTarget _target;

    public RoslynDefinitionTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynDefinitionTool>();

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);
        var (service, resolveError) = _target.Resolve(context);
        if (service is null)
        {
            return resolveError!;
        }

        var (fullPath, error) = RoslynToolPaths.Resolve(service, args.Path);
        if (fullPath is null)
        {
            return error!;
        }

        var root = RoslynToolPaths.Root(service);
        var solution = await service.GetSolutionAsync(cancellationToken);
        var doc = RoslynService.FindDocument(solution, fullPath);
        if (doc is null)
        {
            return $"Error: document not found in solution: {args.Path}";
        }

        var syntaxRoot = await doc.GetSyntaxRootAsync(cancellationToken);
        if (syntaxRoot is null)
        {
            return "Error: failed to parse document";
        }

        var candidates = syntaxRoot.DescendantTokens()
            .Where(t => t.Text == args.Name)
            .Where(t => t.GetLocation().GetLineSpan().StartLinePosition.Line + 1 == args.Line)
            .ToList();
        if (candidates.Count == 0)
        {
            return $"Error: identifier '{args.Name}' not found on line {args.Line} of {args.Path}";
        }
        var token = candidates[0];

        var model = await doc.GetSemanticModelAsync(cancellationToken);
        if (model is null)
        {
            return "Error: failed to get semantic model";
        }
        var symbol = await SymbolFinder.FindSymbolAtPositionAsync(
            model, token.SpanStart, solution.Workspace, cancellationToken);
        if (symbol is null)
        {
            return $"No symbol found for '{args.Name}' at {args.Path}:{args.Line}";
        }

        return await LocationFormatter.DeclarationAsync(symbol, root, cancellationToken);
    }
}