using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Чертёж типа по имени (порт QP CSharpClassMapTool): где объявлен тип и все его
/// члены с диапазонами строк и первыми строками комментариев — карта класса без
/// чтения всего файла (запрос по имени, путь файла не нужен).
/// </summary>
[Tool(ToolNames.RoslynClassMap,
    "Show the blueprint of a C# type by name in the harness solution: where it is declared " +
    "and all its members with line ranges (':12' or ':12-45' for a multi-line member) and " +
    "the first line of the comment above each. Use to get a map of a class without reading " +
    "the whole file (query by name, no need to know the file path). Paths are relative to " +
    "the solution root.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynClassMapTool : ITool
{
    private const int MaxMatches = 3;
    private const int MaxOutputLength = 16000;

    public sealed class Args
    {
        [ToolParameter("Type name, e.g. RoslynService", Required = true)]
        public string Name { get; set; } = string.Empty;
    }

    private readonly RoslynToolTarget _target;

    public RoslynClassMapTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynClassMapTool>();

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
        var builder = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = 0;

        foreach (var project in solution.Projects)
        {
            if (found >= MaxMatches)
            {
                break;
            }
            var types = await SymbolFinder.FindDeclarationsAsync(project, args.Name, ignoreCase: false,
                SymbolFilter.Type, cancellationToken);
            foreach (var type in types)
            {
                var location = type.Locations.FirstOrDefault(l => l.IsInSource);
                if (location is null)
                {
                    continue;
                }
                var span = location.GetLineSpan();
                var doc = RoslynService.FindDocument(solution, span.Path ?? string.Empty);
                if (doc is null)
                {
                    continue;
                }
                // Один тип находится столько раз, сколько проектов ссылается на его
                // проект: без дедупа по файлу «чертёж» печатался трижды подряд.
                if (!seen.Add(span.Path ?? string.Empty))
                {
                    continue;
                }
                var syntaxRoot = await doc.GetSyntaxRootAsync(cancellationToken);
                if (syntaxRoot is null)
                {
                    continue;
                }
                var line = span.StartLinePosition.Line;
                var node = syntaxRoot.DescendantNodes().OfType<TypeDeclarationSyntax>()
                    .FirstOrDefault(t => t.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line == line);
                if (node is null)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }
                builder.Append(RoslynToolPaths.Display(service, span.Path ?? "?")).Append('\n');
                TypeMapFormatter.AppendType(builder, node, string.Empty);
                found++;
                if (found >= MaxMatches || builder.Length > MaxOutputLength)
                {
                    break;
                }
            }
        }

        if (found == 0)
        {
            return $"no type named '{args.Name}' found";
        }
        if (builder.Length > MaxOutputLength)
        {
            builder.Length = MaxOutputLength;
            builder.Append("\n... (truncated — read the file with read_file offset/limit for the rest)");
        }
        return builder.ToString();
    }
}