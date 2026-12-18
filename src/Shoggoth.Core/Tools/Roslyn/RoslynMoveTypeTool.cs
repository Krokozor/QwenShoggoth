using System.Text;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Перенос типа в другой файл/namespace (порт QP CSharpMoveTypeTool). Ядро —
/// чистая функция <see cref="RoslynMoveTypeCore"/> (Solution → отчёт); тул —
/// тонкая обёртка: солюшен → ядро → запись файлов на диск → применение к живому
/// workspace. Безопасность — та же, что у rename: пробный результат компилируется
/// до сохранения, новые ошибки → отмена. v1-ограничения: только top-level типы
/// (не вложенные), не partial (все части сразу), usings переносятся консервативно
/// (все из исходного файла), квалификаторы OldNs.Type переписываются текстом.
/// </summary>
[Tool(ToolNames.RoslynMoveType,
    "Move a C# top-level type to another file and/or namespace in the harness solution. The " +
    "type declaration is extracted from its current file, written to the target file (inside " +
    "the target namespace), all usings from the source file are carried over, references are " +
    "updated (qualified 'OldNs.Type' rewritten to 'NewNs.Type'; a 'using' is added to files " +
    "that refer to the type unqualified). Paths are relative to the solution root. Before " +
    "saving, the result is compiled — if the move breaks anything (e.g. a same-named type in " +
    "the target namespace), it is rejected and nothing is changed. Limitations: top-level " +
    "types only (not nested), not partial classes (move all parts together), cosmetic " +
    "formatting is not preserved (run a formatter afterwards if it matters).",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynMoveTypeTool : ITool
{
    public sealed class Args
    {
        [ToolParameter("Type name to move", Required = true)]
        public string Name { get; set; } = string.Empty;

        [ToolParameter("File of the declaration (relative to the solution root), disambiguates same-named types")]
        public string? File { get; set; }

        [ToolParameter("Target file path (relative to the solution root)", Required = true)]
        public string NewFile { get; set; } = string.Empty;

        [ToolParameter("Target namespace (omit to keep the current one)")]
        public string? NewNamespace { get; set; }
    }

    private readonly RoslynToolTarget _target;

    public RoslynMoveTypeTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynMoveTypeTool>();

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

        // Цель записи — внутри корня солюшена (path traversal отсечён: тулза пишет на диск).
        var (newFilePath, error) = RoslynToolPaths.ResolveInside(service, args.NewFile, "new_file");
        if (newFilePath is null)
        {
            return error!;
        }
        // Ядро резолвит newFile от root — передаём абсолютный путь (ResolvePath
        // пропускает rooted-пути как есть), в отчёте показываем исходный аргумент.
        var root = RoslynToolPaths.Root(service);
        var solution = await service.GetSolutionAsync(cancellationToken);

        var outcome = await RoslynMoveTypeCore.ApplyAsync(
            solution, args.Name, args.File, newFilePath, args.NewNamespace, root, cancellationToken);
        if (outcome.Error is not null)
        {
            return outcome.Error;
        }
        if (outcome.FileWrites is null || outcome.ChangedFiles is null || outcome.UsagesPerFile is null)
        {
            return "no changes";
        }

        // 1. Диск (до ApplyChanges: _loadedAt=Now покрывает новые write-time файлов).
        //    System.IO.File явно: File без префикса может резолвиться в член класса.
        foreach (var (path, text) in outcome.FileWrites)
        {
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
            }
            await System.IO.File.WriteAllTextAsync(path, text, cancellationToken);
        }
        // 2. Живой workspace.
        await service.ApplyChangesAsync(outcome.Modified!, cancellationToken);

        var builder = new StringBuilder();
        builder.AppendLine($"moved '{args.Name}' ({outcome.OldNamespace ?? "<global>"}) → {outcome.NewNamespace ?? "<global>"} / {args.NewFile}");
        builder.AppendLine($"  new file: {args.NewFile}");
        foreach (var (path, note) in outcome.ChangedFiles)
        {
            builder.AppendLine($"  modified: {RoslynToolPaths.Display(service, path)} ({note})");
        }
        builder.AppendLine($"  {outcome.TotalUsages} usage location(s) across {outcome.UsagesPerFile.Count} file(s)");
        builder.AppendLine("  diagnostics: clean (pre-save compile check passed)");
        return builder.ToString().TrimEnd();
    }
}