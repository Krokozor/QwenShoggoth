using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Ссылки на символ, сгруппированные по декларации (порт QP CSharpReferencesTool):
/// заголовок группы несёт декларацию (с диапазоном строк и комментарием), строки
/// ниже — использования с file:line и сниппетом. Семантический поиск — без ложных
/// срабатываний текстового grep.
/// </summary>
[Tool(ToolNames.RoslynReferences,
    "Find all references (usages) of a C# symbol by name in the harness solution, grouped by " +
    "the declaration they belong to. Each group header shows the declaration (kind, signature, " +
    "file:12-45 and the comment above it); each usage line shows file:line and a code snippet. " +
    "Paths are relative to the solution root. Semantic search — no false positives from text grep.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynReferencesTool : ITool
{
    private const int MaxReferences = 50;
    private const int MaxGroups = 20;
    private const int MaxSnippetLength = 120;

    public sealed class Args
    {
        [ToolParameter("Symbol name to find references for, e.g. RoslynService or RebuildService", Required = true)]
        public string Name { get; set; } = string.Empty;
    }

    private readonly RoslynToolTarget _target;

    public RoslynReferencesTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynReferencesTool>();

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
        // Два множества намеренно: ключ декларации («path:12-45») и ключ использования
        // («path:12») в одном множестве склеились бы на однострочных декларациях.
        var seenDeclarations = new HashSet<string>(StringComparer.Ordinal);
        var seenUsages = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<string>();
        var textCache = new Dictionary<DocumentId, SourceText>();
        var total = 0;
        var truncated = false;
        var done = false;

        foreach (var project in solution.Projects)
        {
            if (done)
            {
                break;
            }
            var declarations = await SymbolFinder.FindDeclarationsAsync(project, args.Name, ignoreCase: false,
                SymbolFilter.All, cancellationToken);
            foreach (var symbol in declarations)
            {
                if (done)
                {
                    break;
                }
                // Перегрузка (ISymbol, Solution): ищем ссылки по всему солюшену,
                // в том числе в других проектах.
                var element = await LocationFormatter.ElementAsync(symbol, root, cancellationToken);
                if (element.File is null || !seenDeclarations.Add(element.Reference))
                {
                    // Один и тот же символ находится столько раз, сколько проектов
                    // ссылается на его проект — без дедупа группа дублируется.
                    continue;
                }
                var lines = new List<string>();
                var references = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken);
                foreach (var reference in references)
                {
                    foreach (var referenceLocation in reference.Locations)
                    {
                        var where = LocationFormatter.Usage(referenceLocation.Location, root);
                        if (where is null || !seenUsages.Add(where))
                        {
                            continue;
                        }
                        var snippet = await GetSnippetAsync(
                            referenceLocation.Document, textCache,
                            referenceLocation.Location.GetLineSpan().StartLinePosition.Line, cancellationToken);
                        lines.Add($"  {where}: {snippet}");
                        total++;
                        if (total >= MaxReferences || groups.Count >= MaxGroups)
                        {
                            truncated = true;
                            done = true;
                            break;
                        }
                    }
                    if (done)
                    {
                        break;
                    }
                }
                // Декларация без использований — тоже ответ на вопрос «где это используется».
                if (lines.Count == 0 && !done)
                {
                    lines.Add("  (no usages found)");
                }
                if (lines.Count > 0)
                {
                    groups.Add(LocationFormatter.Declaration(element, symbol) + "\n" + string.Join('\n', lines));
                }
            }
        }

        if (groups.Count == 0)
        {
            return $"no references to '{args.Name}' found";
        }
        var builder = new StringBuilder();
        builder.Append(total == 0
            ? $"declarations of '{args.Name}' ({groups.Count}), no usages:\n"
            : $"{total} reference(s) to '{args.Name}' in {groups.Count} declaration(s):\n");
        builder.Append(string.Join('\n', groups));
        if (truncated)
        {
            builder.Append($"\n... (truncated at {MaxReferences} references / {MaxGroups} declarations)");
        }
        return builder.ToString();
    }

    private static async Task<string> GetSnippetAsync(
        Document document, Dictionary<DocumentId, SourceText> cache, int line, CancellationToken cancellationToken)
    {
        if (!cache.TryGetValue(document.Id, out var text))
        {
            text = await document.GetTextAsync(cancellationToken);
            cache[document.Id] = text;
        }
        var lineText = text.Lines[line].ToString().Trim();
        return lineText.Length > MaxSnippetLength ? lineText[..MaxSnippetLength] + "…" : lineText;
    }
}