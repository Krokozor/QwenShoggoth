using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Поиск деклараций символа по имени (порт QP CSharpSymbolTool): kind, сигнатура,
/// file:line (для многострочной декларации — диапазон строк) + первая строка
/// комментария над декларацией.
/// </summary>
[Tool(ToolNames.RoslynSymbol,
    "Find C# symbol declarations by name in the harness solution (Shoggoth.slnx). " +
    "Returns kind, signature and file:line — for a multi-line declaration the whole line " +
    "range (file:12-45) plus the first line of the comment above it, so you know what the " +
    "element is and where it ends. Paths are relative to the solution root.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynSymbolTool : ITool
{
    private const int MaxResults = 50;

    public sealed class Args
    {
        [ToolParameter("Symbol name to find, e.g. RoslynService or RebuildService", Required = true)]
        public string Name { get; set; } = string.Empty;
    }

    private readonly RoslynToolTarget _target;

    public RoslynSymbolTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynSymbolTool>();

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
        var root = RoslynToolPaths.Root(service);
        var solution = await service.GetSolutionAsync(cancellationToken);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<string>();

        foreach (var project in solution.Projects)
        {
            // Один и тот же символ находится столько раз, сколько проектов ссылается на
            // его проект: без дедупа по месту декларации выдача из семи одинаковых строк.
            var symbols = await SymbolFinder.FindDeclarationsAsync(project, args.Name, ignoreCase: false,
                SymbolFilter.All, cancellationToken);
            foreach (var symbol in symbols)
            {
                if (!symbol.Locations.Any(l => l.IsInSource))
                {
                    continue;
                }
                var element = await LocationFormatter.ElementAsync(symbol, root, cancellationToken);
                if (!seen.Add(element.Reference))
                {
                    continue;
                }
                results.Add(LocationFormatter.Declaration(element, symbol));
                if (results.Count >= MaxResults)
                {
                    return string.Join('\n', results) + $"\n... (truncated at {MaxResults})";
                }
            }
        }

        return results.Count > 0 ? string.Join('\n', results) : $"no symbol named '{args.Name}' found";
    }
}