using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Вызывающие, сгруппированные по декларации вызываемого метода (порт QP
/// CSharpCallersTool): заголовок группы — сама декларация (диапазон строк +
/// комментарий), строки ниже — вызывающие с file:line и описанием. Тело метода
/// по одной строке начала не угадать, а понять, кто именно его зовёт, по одному
/// имени — нельзя (одноимённых методов бывает много).
/// </summary>
[Tool(ToolNames.RoslynCallers,
    "Find all callers of a C# method (call hierarchy) by method name in the harness solution, " +
    "grouped by the declaration they call. Group header: the called declaration (kind, " +
    "signature, file:12-45 and the comment above it); each line: the calling symbol with its " +
    "file:line (relative to the solution root), its own comment and '(indirect)' for indirect " +
    "callers. Use for impact analysis before refactoring.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynCallersTool : ITool
{
    private const int MaxCallers = 50;
    private const int MaxMethods = 20;

    public sealed class Args
    {
        [ToolParameter("Method name to find callers for, e.g. GetSolutionAsync", Required = true)]
        public string Name { get; set; } = string.Empty;
    }

    private readonly RoslynToolTarget _target;

    public RoslynCallersTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynCallersTool>();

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
        var groups = new List<string>();
        var total = 0;
        var done = false;

        foreach (var project in solution.Projects)
        {
            if (done)
            {
                break;
            }
            // SymbolFilter в Roslyn 5.x упрощён (Type/Member/All); из членов берём только методы.
            var methods = (await SymbolFinder.FindDeclarationsAsync(project, args.Name, ignoreCase: false,
                    SymbolFilter.Member, cancellationToken))
                .OfType<IMethodSymbol>();
            foreach (var method in methods)
            {
                if (done)
                {
                    break;
                }
                // Метод находится столько раз, сколько проектов ссылается на его проект —
                // без дедупа по месту декларации группа (и её вызывающие) повторяется.
                var element = await LocationFormatter.ElementAsync(method, root, cancellationToken);
                if (element.File is null || !seen.Add(element.Reference))
                {
                    continue;
                }
                var lines = new List<string>();
                var callers = await SymbolFinder.FindCallersAsync(method, solution, cancellationToken);
                foreach (var caller in callers)
                {
                    var where = LocationFormatter.Usage(caller.Locations.FirstOrDefault(l => l.IsInSource), root)
                                ?? "(no source location)";
                    var suffix = caller.IsDirect ? string.Empty : " (indirect)";
                    var doc = await LocationFormatter.DocAsync(caller.CallingSymbol, root, cancellationToken);
                    lines.Add(LocationFormatter.WithDoc(
                        $"  {caller.CallingSymbol.ToDisplayString()} — {where}{suffix}", doc));
                    total++;
                    if (total >= MaxCallers || groups.Count >= MaxMethods)
                    {
                        done = true;
                        break;
                    }
                }
                if (lines.Count > 0)
                {
                    groups.Add(LocationFormatter.Declaration(element, method) + "\n" + string.Join('\n', lines));
                }
            }
        }

        if (groups.Count == 0)
        {
            return $"no callers of '{args.Name}' found";
        }
        var builder = new StringBuilder();
        builder.Append(total).Append(" caller(s) of '").Append(args.Name).Append("' in ")
            .Append(groups.Count).Append(" declaration(s):\n");
        builder.Append(string.Join('\n', groups));
        if (done)
        {
            builder.Append($"\n... (truncated at {MaxCallers} callers / {MaxMethods} declarations)");
        }
        return builder.ToString();
    }
}