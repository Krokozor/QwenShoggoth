using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// План файла (порт QP CSharpOutlineTool): типы и члены файла с диапазонами строк
/// и первыми строками комментариев — как document outline, без чтения файла.
/// </summary>
[Tool(ToolNames.RoslynOutline,
    "List types and members of a C# file in the harness solution, like a document outline. " +
    "Each line shows the element's line range (':12' or ':12-45' for a multi-line type/method) " +
    "and the first line of the comment above it, so you know what the element is and where it " +
    "ends without reading the file. Path is relative to the solution root.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynOutlineTool : ITool
{
    // Строки с комментариями несут больше смысла, чем раньше, — потолок выше,
    // но обрезка по-прежнему видна модели и подсказывает, как добрать остаток.
    private const int MaxOutputLength = 16000;

    public sealed class Args
    {
        [ToolParameter("File path relative to the solution root, e.g. src/Shoggoth.Core/Roslyn/RoslynService.cs", Required = true)]
        public string Path { get; set; } = string.Empty;
    }

    private readonly RoslynToolTarget _target;

    public RoslynOutlineTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynOutlineTool>();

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

        var builder = new StringBuilder();
        foreach (var type in syntaxRoot.DescendantNodes().OfType<TypeDeclarationSyntax>()
                     // Только верхний уровень: вложенные типы печатает рекурсия
                     // TypeMapFormatter.
                     .Where(t => t.Parent is CompilationUnitSyntax
                         or FileScopedNamespaceDeclarationSyntax
                         or NamespaceDeclarationSyntax))
        {
            TypeMapFormatter.AppendType(builder, type, string.Empty);
            if (builder.Length > MaxOutputLength)
            {
                builder.Append("... (truncated — narrow to a single type with roslyn_class_map " +
                               "or read_file with offset/limit)");
                return builder.ToString();
            }
        }

        return builder.Length > 0 ? builder.ToString() : "no types found in file";
    }
}