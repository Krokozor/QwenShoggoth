using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace Shoggoth.Core.Roslyn;

/// <summary>
/// Ядро безопасного массового переименования символа (антидот regex-замен по
/// всему коду): чистая функция Solution → (Solution, отчёт). Порт из QP
/// (CSharpRenameTool.cs / CSharpRenameCore). Тестируется на in-memory
/// AdhocWorkspace без прикосновения к живому солюшену.
///
/// Коллизии имён ловит компилятор: пробный rename применяется в памяти,
/// затронутые проекты компилируются, новые ошибки → отмена (ничего не
/// сохраняется). XML-doc cref'ы не обновляются (косметика, не компиляция).
/// </summary>
internal static class RoslynRenameCore
{
    public sealed class Outcome
    {
        public string? Error { get; init; }
        public IReadOnlyList<(string Description, string Path)>? Candidates { get; init; }
        public Solution? Modified { get; init; }
        public IReadOnlyList<(Document Document, string NewText)>? ChangedDocuments { get; init; }
        public IReadOnlyList<(string Path, int Locations)>? ChangedFiles { get; init; }
        public int TotalLocations { get; init; }
        public string SymbolDescription { get; init; } = string.Empty;
    }

    /// <summary>
    /// root — корень, от которого форматируются пути в отчёте и резолвится относительный
    /// file-параметр (корень солюшена; in-memory-тесты — любая папка).
    /// </summary>
    public static async Task<Outcome> ApplyAsync(
        Solution solution, string name, string newName, string? file, int? line, string root, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            return new Outcome { Error = "Error: new name is empty." };
        }
        // Резервные ключевые слова блокируем; контекстуальные (async, value, ...)
        // легальны как имена — IsReservedKeyword их не помечает.
        var keywordKind = SyntaxFacts.GetKeywordKind(newName);
        if (keywordKind != SyntaxKind.None && SyntaxFacts.IsReservedKeyword(keywordKind))
        {
            return new Outcome { Error = $"Rename rejected: '{newName}' is a C# keyword." };
        }

        // 1. Декларации (дедуп по месту: FindDeclarationsAsync возвращает metadata-копии
        //    символа из каждого проекта-ссыльщика).
        var declarations = await FindDeclarationsAsync(solution, name, ct);
        if (declarations.Count == 0)
        {
            return new Outcome { Error = $"symbol '{name}' not found" };
        }
        if (file is not null || line is not null)
        {
            var match = declarations.FirstOrDefault(d => MatchesLocation(d, file, line, root));
            if (match is null)
            {
                return new Outcome { Error = $"declaration of '{name}' not found at {file}:{line}" };
            }
            declarations = new List<ISymbol> { match };
        }
        if (declarations.Count > 1)
        {
            var candidates = declarations
                .Select(d => (
                    Description: Describe(d),
                    Path: FormatLocation(d.Locations.FirstOrDefault(l => l.IsInSource), root)))
                .ToList();
            return new Outcome
            {
                Error = $"Ambiguous — {candidates.Count} symbols named '{name}'. " +
                        "Pass file (and line) of the declaration to disambiguate.\n" +
                        string.Join("\n", candidates.Select(c => $"  {c.Description} — {c.Path}")),
                Candidates = candidates,
            };
        }

        var symbol = declarations[0];

        // 2. Все ссылки по солюшену → замены по документам.
        //    Документ ищем по identity синтаксического дерева: Location.GetLineSpan().Path
        //    null для in-memory документов (тесты), а tree — есть всегда.
        var documentsByTree = new Dictionary<SyntaxTree, DocumentId>();
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                var tree = await document.GetSyntaxTreeAsync(ct);
                if (tree is not null && !documentsByTree.ContainsKey(tree))
                {
                    documentsByTree[tree] = document.Id;
                }
            }
        }

        var byDocument = new Dictionary<DocumentId, List<(int Position, int Length)>>();
        var affectedProjects = new HashSet<ProjectId>();

        // Аудит #138: позиции деклараций (якорь пост-проверки привязок) и позиции
        // имён конструкторов/деструкторов (исключены из пост-проверки — они биндятся
        // к символам конструктора/деструктора, а не к типу).
        var declPositions = new Dictionary<DocumentId, List<int>>();
        var exemptPositions = new Dictionary<DocumentId, HashSet<int>>();

        // Декларация сама по себе: FindReferencesAsync в этой версии Roslyn возвращает
        // только ИСПОЛЬЗОВАНИЯ, декларацию в locations нет (проверено пробником).
        // Без этого rename переименовал бы вызовы, но не сам член → сломанный код.
        foreach (var declaration in symbol.Locations.Where(l => l.IsInSource))
        {
            var tree = declaration.SourceTree;
            if (tree is null || !documentsByTree.TryGetValue(tree, out var documentId))
            {
                continue;
            }
            // Span декларации начинается с модификатора (public ...): ищем именно
            // токен имени внутри узла декларации.
            var syntaxRoot = await tree.GetRootAsync(ct);
            var node = syntaxRoot.FindNode(declaration.SourceSpan);
            var namePosition = FindDeclarationNamePosition(node, name);
            if (namePosition is null)
            {
                continue;
            }
            AddReplacement(byDocument, solution, documentId, namePosition.Value, name.Length, affectedProjects);
            if (!declPositions.TryGetValue(documentId, out var declList))
            {
                declList = [];
                declPositions[documentId] = declList;
            }
            declList.Add(namePosition.Value);
            // Конструкторы/деструкторы носят имя типа, но их локаций в
            // symbol.Locations нет — только декларация типа (проверено пробником:
            // у типа одна локация, сам идентификатор). Без явного обхода rename
            // типа ломал класс с конструктором (CS1520: «метод без типа
            // возвращаемого значения»). Кейсы Constructor/Destructor в
            // FindDeclarationNamePosition покрывают лишь случай, когда
            // декларация конструктора приходит отдельной локацией.
            if (node is TypeDeclarationSyntax typeDecl)
            {
                foreach (var member in typeDecl.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    if (member.Identifier.Text == name)
                    {
                        AddReplacement(byDocument, solution, documentId,
                            member.Identifier.SpanStart, name.Length, affectedProjects);
                        AddExempt(exemptPositions, documentId, member.Identifier.SpanStart);
                    }
                }
                foreach (var destructor in typeDecl.Members.OfType<DestructorDeclarationSyntax>())
                {
                    if (destructor.Identifier.Text == name)
                    {
                        AddReplacement(byDocument, solution, documentId,
                            destructor.Identifier.SpanStart, name.Length, affectedProjects);
                        AddExempt(exemptPositions, documentId, destructor.Identifier.SpanStart);
                    }
                }
            }
        }

        foreach (var reference in await SymbolFinder.FindReferencesAsync(symbol, solution, ct))
        {
            foreach (var referenceLocation in reference.Locations)
            {
                var location = referenceLocation.Location;
                if (!location.IsInSource)
                {
                    continue;
                }
                var tree = location.SourceTree;
                if (tree is null || !documentsByTree.TryGetValue(tree, out var documentId))
                {
                    continue;
                }
                if (!byDocument.TryGetValue(documentId, out var list))
                {
                    list = new List<(int, int)>();
                    byDocument[documentId] = list;
                }
                AddReplacement(byDocument, solution, documentId, location.SourceSpan.Start, name.Length, affectedProjects);
            }
        }
        if (byDocument.Count == 0)
        {
            return new Outcome { Error = $"no references to '{name}' found" };
        }

        var totalLocations = byDocument.Values.Sum(l => l.Count);

        // 3. Пробный rename в памяти.
        var modified = solution;
        var changedDocuments = new List<(Document, string)>();
        var appliedByDocument = new Dictionary<DocumentId, List<int>>();
        foreach (var (documentId, replacements) in byDocument)
        {
            var document = modified.GetDocument(documentId)!;
            var text = await document.GetTextAsync(ct);
            var newText = text.ToString();
            var applied = new List<int>();
            // Замены с конца — позиции не сдвигаются.
            foreach (var (position, length) in replacements.OrderByDescending(r => r.Position))
            {
                // Проверка: именно имя (не префикс длинного слова).
                if (newText.Substring(position, length) != name)
                {
                    continue;
                }
                var next = position + length;
                if (next < newText.Length && (char.IsLetterOrDigit(newText[next]) || newText[next] == '_'))
                {
                    continue;
                }
                newText = newText[..position] + newName + newText[next..];
                applied.Add(position);
            }
            appliedByDocument[documentId] = applied;
            modified = modified.WithDocumentText(documentId, SourceText.From(newText));
            changedDocuments.Add((modified.GetDocument(documentId)!, newText));
        }

        // 4. Коллизии ловит компилятор: дифф ошибок до/после по затронутым проектам.
        var newErrors = await DiffErrorsAsync(solution, modified, affectedProjects, root, ct);
        if (newErrors.Count > 0)
        {
            return new Outcome
            {
                Error = $"Rename rejected: '{newName}' collides ({newErrors.Count} compiler error(s)). Nothing changed.\n" +
                        string.Join("\n", newErrors.Take(10).Select(e => "  " + e)),
            };
        }

        // 4.5. Аудит #138: текстовая замена может «перехватить» ссылку на коллидирующий
        // символ — rename поля Cost → extra превращает `Cost + extra` в `extra + extra`,
        // где оба операнда теперь параметр. Компилятор ошибок не видит, но семантика
        // меняется. Проверяем привязки пробного результата до записи на диск.
        var bindingViolations = await CheckReferenceBindingsAsync(
            modified, appliedByDocument, declPositions, exemptPositions, name, newName, ct);
        if (bindingViolations.Count > 0)
        {
            return new Outcome
            {
                Error = $"Rename rejected: '{name}' → '{newName}' меняет привязку {bindingViolations.Count} " +
                        $"ссылки (например, теперь '{bindingViolations[0]}'). Компилятор ошибок не показывает, " +
                        "но семантика кода меняется. Ничего не изменено.",
            };
        }

        var changedFiles = byDocument
            .Select(kv => (
                Path: FormatPath(kv.Key, solution, root),
                Locations: kv.Value.Count))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

        return new Outcome
        {
            Modified = modified,
            ChangedDocuments = changedDocuments,
            ChangedFiles = changedFiles,
            TotalLocations = totalLocations,
            SymbolDescription = Describe(symbol),
        };
    }

    /// <summary>
    /// Дедуп по позиции: FindReferencesAsync возвращает «семью» символа (у свойства:
    /// само свойство, авто-поле, геттеры — все с декларацией в одной позиции),
    /// иначе замена и счётчик задвоены.
    /// </summary>
    private static void AddReplacement(
        Dictionary<DocumentId, List<(int Position, int Length)>> byDocument,
        Solution solution, DocumentId documentId, int position, int length, HashSet<ProjectId> affectedProjects)
    {
        if (!byDocument.TryGetValue(documentId, out var list))
        {
            list = new List<(int, int)>();
            byDocument[documentId] = list;
        }
        if (list.Any(r => r.Position == position))
        {
            return;
        }
        list.Add((position, length));
        affectedProjects.Add(solution.GetDocument(documentId)!.Project.Id);
    }

    private static void AddExempt(
        Dictionary<DocumentId, HashSet<int>> exemptPositions, DocumentId documentId, int position)
    {
        if (!exemptPositions.TryGetValue(documentId, out var set))
        {
            set = [];
            exemptPositions[documentId] = set;
        }
        set.Add(position);
    }

    /// <summary>
    /// Аудит #138: после текстовой замены каждая ссылка должна остаться привязана
    /// к переименованному символу. Якорь — символ декларации (GetDeclaredSymbol в
    /// позиции объявления); для каждой затронутой ссылки резолвим символ в пробном
    /// решении (GetSymbolInfo). Привязка не к якорю → нарушение. Позиции деклараций
    /// и имён конструкторов/деструкторов исключены. Символы из разных компиляций
    /// (cross-project) сравниваем по Kind + display-имени.
    /// </summary>
    private static async Task<List<string>> CheckReferenceBindingsAsync(
        Solution modified,
        Dictionary<DocumentId, List<int>> appliedByDocument,
        Dictionary<DocumentId, List<int>> declPositions,
        Dictionary<DocumentId, HashSet<int>> exemptPositions,
        string name, string newName, CancellationToken ct)
    {
        var delta = newName.Length - name.Length;
        var violations = new List<string>();

        // Якорь: переименованный символ — GetDeclaredSymbol в первой позиции декларации.
        ISymbol? renamed = null;
        foreach (var (documentId, decls) in declPositions)
        {
            if (decls.Count == 0)
            {
                continue;
            }
            var doc = modified.GetDocument(documentId);
            var tree = doc is null ? null : await doc.GetSyntaxTreeAsync(ct);
            var semantic = doc is null ? null : await doc.GetSemanticModelAsync(ct);
            if (tree is null || semantic is null)
            {
                continue;
            }
            var root = await tree.GetRootAsync(ct);
            var applied = appliedByDocument.TryGetValue(documentId, out var ap) ? ap : [];
            applied.Sort();
            var idx = applied.IndexOf(decls[0]);
            var declShifted = idx >= 0 ? decls[0] + delta * idx : decls[0];
            if (declShifted < 0 || declShifted >= root.Span.Length)
            {
                continue;
            }
            var declToken = root.FindToken(declShifted);
            if (declToken.Parent is null)
            {
                continue;
            }
            renamed = semantic.GetDeclaredSymbol(declToken.Parent, ct);
            if (renamed is not null)
            {
                break;
            }
        }
        if (renamed is null)
        {
            return violations; // якорь не разрешился — rename не блокируем
        }

        foreach (var (documentId, applied) in appliedByDocument)
        {
            if (applied.Count == 0)
            {
                continue;
            }
            var document = modified.GetDocument(documentId);
            if (document is null)
            {
                continue;
            }
            var tree = await document.GetSyntaxTreeAsync(ct);
            var semantic = await document.GetSemanticModelAsync(ct);
            if (tree is null || semantic is null)
            {
                continue;
            }
            var root = await tree.GetRootAsync(ct);
            applied.Sort();
            var decls = declPositions.TryGetValue(documentId, out var d) ? d : [];
            var exempt = exemptPositions.TryGetValue(documentId, out var e) ? e : null;
            for (var i = 0; i < applied.Count; i++)
            {
                var pos = applied[i];
                if (decls.Contains(pos))
                {
                    continue; // декларация — якорь
                }
                if (exempt is not null && exempt.Contains(pos))
                {
                    continue; // имя конструктора/деструктора
                }
                var shifted = pos + delta * i;
                if (shifted < 0 || shifted >= root.Span.Length)
                {
                    continue;
                }
                var token = root.FindToken(shifted);
                if (token.Span.Start != shifted || token.Parent is null)
                {
                    continue;
                }
                var bound = semantic.GetSymbolInfo(token.Parent, ct).Symbol;
                if (bound is null)
                {
                    continue; // не резолвится — реальный сломает DiffErrors
                }
                if (!SameSymbol(bound, renamed))
                {
                    violations.Add($"{name} → {bound.ToDisplayString()}");
                }
            }
        }
        return violations;
    }

    private static bool SameSymbol(ISymbol a, ISymbol b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (SymbolEqualityComparer.Default.Equals(a, b))
        {
            return true;
        }
        // Generic-типы/методы: якорь — ОПРЕДЕЛЕНИЕ (Foo<T>), а ссылка резолвится в
        // КОНСТРУИРОВАННЫЙ тип (Foo<int>) — это тот же generic, просто с подставленными
        // аргументами. SymbolEqualityComparer их считает разными, и без этой проверки
        // rename generic-типа ложно отклонялся бы (#138). У не-generic символов
        // OriginalDefinition == сам символ, так что детекция #138 (поле→параметр) не
        // ослабляется: Cost и extra остаются разными OriginalDefinition.
        if (SymbolEqualityComparer.Default.Equals(a.OriginalDefinition, b.OriginalDefinition))
        {
            return true;
        }
        // Cross-compilation (разные проекты): kind + display-имя.
        var kindA = a.Kind;
        var kindB = b.Kind;
        return kindA == kindB
            && string.Equals(a.ToDisplayString(), b.ToDisplayString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Позиция токена ИМЕНИ внутри узла декларации (span декларации начинается с
    /// модификатора, а имя — где-то внутри). Для поля — декларатор с нашим именем.
    /// </summary>
    private static int? FindDeclarationNamePosition(SyntaxNode? node, string name)
    {
        switch (node)
        {
            case TypeDeclarationSyntax type:
                return type.Identifier.SpanStart;
            case MethodDeclarationSyntax method:
                return method.Identifier.SpanStart;
            case PropertyDeclarationSyntax property:
                return property.Identifier.SpanStart;
            case EventDeclarationSyntax e:
                return e.Identifier.SpanStart;
            case FieldDeclarationSyntax field:
                // public int Bar, Baz; — декларатор с нашим именем
                return field.Declaration.Variables.FirstOrDefault(v => v.Identifier.Text == name)?.Identifier.SpanStart;
            case VariableDeclaratorSyntax declarator:
                // Location поля в этой версии Roslyn — сам декларатор (имя только),
                // не FieldDeclarationSyntax: FindNode(span) возвращает его.
                return declarator.Identifier.Text == name ? declarator.Identifier.SpanStart : null;
            case EnumMemberDeclarationSyntax enumMember:
                return enumMember.Identifier.Text == name ? enumMember.Identifier.SpanStart : null;
            case ConstructorDeclarationSyntax ctor:
                return ctor.Identifier.Text == name ? ctor.Identifier.SpanStart : null;
            case DestructorDeclarationSyntax destructor:
                return destructor.Identifier.Text == name ? destructor.Identifier.SpanStart : null;
            default:
                return null;
        }
    }

    // ─────────────────────────── вспомогательное ───────────────────────────

    private static async Task<List<ISymbol>> FindDeclarationsAsync(Solution solution, string name, CancellationToken ct)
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

    private static bool MatchesLocation(ISymbol symbol, string? file, int? line, string root)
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

    private static string Describe(ISymbol symbol)
    {
        return symbol switch
        {
            IMethodSymbol m => $"method {m.ToDisplayString()}",
            IPropertySymbol p => $"property {p.ToDisplayString()}",
            IFieldSymbol f => $"field {f.ToDisplayString()}",
            IEventSymbol e => $"event {e.ToDisplayString()}",
            ITypeSymbol t => $"type {t.ToDisplayString()}",
            _ => symbol.ToDisplayString(),
        };
    }

    private static string FormatLocation(Location? location, string root)
    {
        if (location is null || !location.IsInSource)
        {
            return "—";
        }
        var span = location.GetLineSpan();
        return $"{FormatPathRaw(span.Path, root)}:{span.StartLinePosition.Line + 1}";
    }

    private static string FormatPath(DocumentId documentId, Solution solution, string root)
    {
        var path = solution.GetDocument(documentId)?.FilePath;
        return path is null ? "<in-memory>" : FormatPathRaw(path, root);
    }

    private static string FormatPathRaw(string? path, string root)
    {
        // In-memory (тесты): относительный путь документа — Relative честно отдаёт его как есть.
        return path is null ? "?" : LocationFormatter.Relative(path, root).Replace('\\', '/');
    }

    /// <summary>Дифф ошибок компиляции до/после rename по затронутым проектам.</summary>
    private static async Task<List<string>> DiffErrorsAsync(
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

    private static string FormatDiagnostic(Diagnostic diagnostic, string root)
    {
        var location = diagnostic.Location.GetLineSpan();
        var path = location.Path is null ? "?" : FormatPathRaw(location.Path, root);
        return $"{diagnostic.Id}: {diagnostic.GetMessage()} ({path}:{location.StartLinePosition.Line + 1})";
    }
}