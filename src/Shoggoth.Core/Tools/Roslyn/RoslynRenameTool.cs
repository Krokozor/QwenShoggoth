using System.Text;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Безопасное массовое переименование символа через Roslyn (порт QP
/// CSharpRenameTool — антидот regex-замен по всему коду). Ядро — чистая функция
/// <see cref="RoslynRenameCore"/> (Solution → отчёт); тул — тонкая обёртка:
/// солюшен → ядро → запись файлов на диск → применение к живому workspace.
/// Коллизии имён ловит компилятор: пробный rename применяется в памяти,
/// затронутые проекты компилируются, новые ошибки → отмена (ничего не сохраняется).
/// XML-doc cref'ы не обновляются (косметика, не компиляция) — честно в ответе.
/// </summary>
[Tool(ToolNames.RoslynRename,
    "Rename a C# symbol across the whole harness solution via Roslyn (safe bulk rename — no " +
    "regex). Updates every reference: call sites, declarations, using directives (for types), " +
    "qualified names. Before saving, the rename is applied in memory and the affected projects " +
    "are compiled — name collisions (e.g. renaming to an existing member or a keyword) are " +
    "rejected with the compiler errors and nothing is changed. If several symbols share the " +
    "name (overloads, same name in different types), pass file and line of the declaration to " +
    "disambiguate; otherwise candidates are listed and nothing is changed. Paths are relative " +
    "to the solution root. XML doc crefs are not updated (cosmetic). After a successful rename " +
    "the test gate (rebuild_harness) is the final safety net.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynRenameTool : ITool
{
    public sealed class Args
    {
        [ToolParameter("Current symbol name to rename", Required = true)]
        public string Name { get; set; } = string.Empty;

        [ToolParameter("New name", Required = true)]
        public string NewName { get; set; } = string.Empty;

        [ToolParameter("File of the declaration (relative to the solution root), disambiguates same-named symbols")]
        public string? File { get; set; }

        [ToolParameter("1-based line of the declaration (with file)")]
        public int? Line { get; set; }
    }

    private readonly RoslynToolTarget _target;

    public RoslynRenameTool(RoslynToolTarget target) => _target = target;

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynRenameTool>();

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

        var outcome = await RoslynRenameCore.ApplyAsync(
            solution, args.Name, args.NewName, args.File, args.Line, root, cancellationToken);
        if (outcome.Error is not null)
        {
            return outcome.Error;
        }
        if (outcome.ChangedDocuments is null || outcome.ChangedFiles is null || outcome.Modified is null)
        {
            return "no changes";
        }

        // 1. Диск (до ApplyChanges: _loadedAt=Now покрывает новые write-time файлов).
        //    System.IO.File явно: File без префикса может резолвиться в член класса.
        foreach (var (doc, newText) in outcome.ChangedDocuments)
        {
            if (doc.FilePath is not null)
            {
                await System.IO.File.WriteAllTextAsync(doc.FilePath, newText, cancellationToken);
            }
        }
        // 2. Живой workspace (следующие Roslyn-инструменты и диагностика видят новый текст).
        await service.ApplyChangesAsync(outcome.Modified, cancellationToken);

        var builder = new StringBuilder();
        builder.AppendLine($"renamed '{args.Name}' → '{args.NewName}' ({outcome.SymbolDescription})");
        builder.AppendLine($"  {outcome.TotalLocations} locations in {outcome.ChangedFiles.Count} files:");
        foreach (var (path, locations) in outcome.ChangedFiles)
        {
            builder.AppendLine($"    {path} ({locations})");
        }
        builder.AppendLine("  diagnostics: clean (pre-save compile check passed)");
        builder.AppendLine("note: XML doc crefs were not updated (cosmetic).");
        return builder.ToString().TrimEnd();
    }
}