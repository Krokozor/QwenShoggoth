using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Shoggoth.Core.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// RoslynRenameCore — ядро безопасного rename (антидот regex-замен), порт QP
/// CSharpRenameCoreTests. Тесты на in-memory AdhocWorkspace: живое солюшен не
/// трогаем (rename в тестах — деструктивная операция). Покрыто: массовая замена
/// по документам, коллизия (ловит компилятор), ключевое слово, неоднозначность +
/// disambiguation по файлу, rename типа со ссылками.
/// </summary>
public sealed class RoslynRenameCoreTests
{
    // In-memory-документы не имеют реальных путей: root — любая папка,
    // используется только для форматирования путей в отчёте ядра.
    private static readonly string TestRoot = Path.GetTempPath();

    private const string SourceA =
        "public class Foo\n{\n    public int Bar { get; set; }\n}";

    private const string SourceB =
        "public class Consumer\n{\n    public int Use(Foo f) { return f.Bar; }\n}";

    private static (AdhocWorkspace Workspace, Solution Solution) CreateWorkspace(string sourceA, string sourceB)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId("Test");
        // Порядок аргументов: (projectId, name, assemblyName, languageName) —
        // язык на ЧЕТВЁРТОМ месте («C#» на третьем даёт мёртвый workspace).
        // BCL-референсы: без них int/object дают CS0518-шум и диагностика
        // до/после rename становится недостоверной.
        var coreLib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var systemRuntime = MetadataReference.CreateFromFile(
            Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"));
        var solution = workspace.CurrentSolution
            .AddProject(projectId, "Test", "Test", "C#")
            .AddDocument(DocumentId.CreateNewId(projectId, "A.cs"), "A.cs", SourceText.From(sourceA))
            .AddDocument(DocumentId.CreateNewId(projectId, "B.cs"), "B.cs", SourceText.From(sourceB))
            .AddMetadataReference(projectId, coreLib)
            .AddMetadataReference(projectId, systemRuntime);
        workspace.TryApplyChanges(solution);
        return (workspace, solution);
    }

    private static Document? FindDocument(Solution solution, string filePath)
    {
        // In-memory документ: FilePath пуст, имя — в Name (проверено пробником).
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (string.Equals(document.Name, filePath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(document.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    return document;
                }
            }
        }
        return null;
    }

    private static async Task<string> DocumentTextAsync(Solution solution, string path)
    {
        var document = FindDocument(solution, path);
        Assert.NotNull(document);
        var text = await document!.GetTextAsync();
        return text.ToString();
    }

    [Fact]
    public async Task Rename_MemberAcrossDocuments_UpdatesAllReferences()
    {
        var (_, solution) = CreateWorkspace(SourceA, SourceB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Bar", "Baz", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Equal(2, outcome.TotalLocations); // декларация (A) + использование (B)
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public int Baz { get; set; }", textA);
        Assert.Contains("return f.Baz;", textB);
        Assert.DoesNotContain("Bar", textA);
        Assert.DoesNotContain("Bar", textB);
    }

    [Fact]
    public async Task Rename_Collision_RejectedByCompiler_NothingChanged()
    {
        const string withCollision =
            "public class Foo\n{\n    public int Bar { get; set; }\n    public int Baz { get; set; }\n}";
        var (_, solution) = CreateWorkspace(withCollision, SourceB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Bar", "Baz", null, null, TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("collides", outcome.Error);
        Assert.Contains("CS0102", outcome.Error);
        Assert.Null(outcome.ChangedFiles);
    }

    [Fact]
    public async Task Rename_ToKeyword_Rejected()
    {
        var (_, solution) = CreateWorkspace(SourceA, SourceB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Bar", "class", null, null, TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("keyword", outcome.Error);
    }

    [Fact]
    public async Task Rename_Ambiguous_ListsCandidates_NothingChanged()
    {
        // Два одноимённых метода в РАЗНЫХ файлах.
        const string mInA = "public class Foo\n{\n    public int M() { return 1; }\n}";
        const string mInB = "public class Other\n{\n    public int M() { return 2; }\n}";
        var (_, solution) = CreateWorkspace(mInA, mInB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "M", "N", null, null, TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("Ambiguous", outcome.Error);
        Assert.Equal(2, outcome.Candidates!.Count);
        Assert.Null(outcome.ChangedFiles);
    }

    [Fact]
    public async Task Rename_Ambiguous_WithFileDisambiguates()
    {
        // file="A.cs" выбирает метод из A.cs; метод из B.cs не тронут.
        const string mInA = "public class Foo\n{\n    public int M() { return 1; }\n}";
        const string mInB = "public class Other\n{\n    public int M() { return 2; }\n}";
        var (_, solution) = CreateWorkspace(mInA, mInB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "M", "N", "A.cs", null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public int N() { return 1; }", textA);
        Assert.Contains("public int M() { return 2; }", textB); // B.cs не тронут
    }

    [Fact]
    public async Task Rename_Type_UpdatesReferences()
    {
        const string typeA =
            "namespace Ns\n{\n    public class Foo\n    {\n        public int Bar { get; set; }\n    }\n}";
        const string typeB =
            "using Ns;\npublic class Consumer\n{\n    public Foo Make() { return new Foo(); }\n}";
        var (_, solution) = CreateWorkspace(typeA, typeB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Foo", "Baz", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public Baz Make() { return new Baz(); }", textB);
        Assert.Contains("using Ns;", textB); // namespace не менялся — using цел
    }

    [Fact]
    public async Task Rename_Field_UpdatesDeclarationAndUsages()
    {
        // Регрессия T-6: Location поля — VariableDeclaratorSyntax, FindDeclarationNamePosition
        // его не знал → декларация не менялась, пробная компиляция отклоняла вызов
        // как «коллизию» и rename поля всегда отбивался.
        var (_, solution) = CreateWorkspace(
            "public class Foo\n{\n    public int Bar;\n}",
            "public class Consumer\n{\n    public int Use(Foo f) { return f.Bar; }\n}");

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Bar", "Baz", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public int Baz;", textA);
        Assert.Contains("return f.Baz;", textB);
    }

    [Fact]
    public async Task Rename_EnumMember_UpdatesDeclarationAndUsages()
    {
        // Регрессия T-6: EnumMemberDeclarationSyntax тоже отсутствовал в кейсах
        // FindDeclarationNamePosition — rename члена enum всегда отклонялся.
        var (_, solution) = CreateWorkspace(
            "public enum Color { Red, Green }",
            "public class Consumer\n{\n    public Color Pick() { return Color.Red; }\n}");

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Red", "Crimson", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("Crimson", textA); // декларация члена enum
        Assert.Contains("return Color.Crimson;", textB);
    }

    [Fact]
    public async Task Rename_Type_WithConstructor_UpdatesConstructorDeclaration()
    {
        // Локаций конструкторов в symbol.Locations нет — их имена переименовывает
        // обход членов TypeDeclarationSyntax (кейс ConstructorDeclarationSyntax в
        // FindDeclarationNamePosition страхует случай отдельной локации).
        var (_, solution) = CreateWorkspace(
            "public class Foo\n{\n    public Foo() { }\n}",
            "public class Consumer\n{\n    public Foo Make() { return new Foo(); }\n}");

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Foo", "Bar", null, null, TestRoot, CancellationToken.None);

        Assert.True(outcome.Error is null, outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public class Bar", textA);
        Assert.Contains("public Bar() { }", textA);
        Assert.Contains("return new Bar();", textB); // ссылки тоже переименованы
    }

    [Fact]
    public async Task Rename_Type_WithDestructor_UpdatesDestructorDeclaration()
    {
        // Кейс DestructorDeclarationSyntax: имя деструктора — тоже имя типа.
        var (_, solution) = CreateWorkspace(
            "public class Foo\n{\n    ~Foo() { }\n}",
            "public class Consumer\n{\n    public Foo Make() { return new Foo(); }\n}");

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Foo", "Bar", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("~Bar() { }", textA);
        Assert.Contains("return new Bar();", textB); // ссылки тоже переименованы
    }

    [Fact]
    public async Task Rename_NotFound_ReturnsError()
    {
        var (_, solution) = CreateWorkspace(SourceA, SourceB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "NoSuchSymbol", "X", null, null, TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("not found", outcome.Error);
    }

    // ── Аудит #138: привязка ссылок после rename ────────────────────────────

    /// <summary>Компилирует проект солюшена (как библиотеку) и вызывает Consumer.Use(3) — результат метода.</summary>
    private static async Task<int> InvokeUseAsync(Solution solution)
    {
        var project = solution.Projects.First();
        var compilation = await project.GetCompilationAsync();
        Assert.NotNull(compilation);
        compilation = compilation!.WithOptions(
            compilation.Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        ms.Seek(0, SeekOrigin.Begin);
        var assembly = Assembly.Load(ms.ToArray());
        var type = assembly.GetType("Consumer");
        Assert.NotNull(type);
        var method = type!.GetMethod("Use");
        Assert.NotNull(method);
        return (int)method!.Invoke(null, [3])!;
    }

    [Fact]
    public async Task Rename_FieldToParameterName_Rejected_BindingChanged()
    {
        // Аудит #138: rename поля Cost → extra, когда в методе есть параметр extra.
        // Ссылка «перехватывается» параметром: `Cost + extra` → `extra + extra`, где
        // оба операнда — параметр. Компилятор ошибок не показывает, но результат
        // метода меняется (Use(3): 13 → 6). До фикса тулза принимала это и рапортовала
        // «diagnostics: clean». Теперь rename отклоняется.
        const string src =
            "public class Consumer\n{\n    private const int Cost = 10;\n    public static int Use(int extra) => Cost + extra;\n}";
        var (_, solution) = CreateWorkspace(src, "public class Other { }");

        Assert.Equal(13, await InvokeUseAsync(solution)); // до: Use(3) == 13

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Cost", "extra", null, null, TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error); // после: отклонено, ничего не меняется
        Assert.Contains("Rename rejected", outcome.Error);
        Assert.Null(outcome.ChangedFiles);
    }

    [Fact]
    public async Task Rename_FieldToNonColliding_KeepsSemantics()
    {
        // Контроль #138: rename Cost → Price (коллизии нет) — проходит, ссылка по-прежнему
        // указывает на поле, результат метода не меняется (Use(3) == 10 + 3 == 13).
        const string src =
            "public class Consumer\n{\n    private const int Cost = 10;\n    public static int Use(int extra) => Cost + extra;\n}";
        var (_, solution) = CreateWorkspace(src, "public class Other { }");

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Cost", "Price", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var text = await DocumentTextAsync(outcome.Modified!, "A.cs");
        Assert.Contains("private const int Price = 10;", text);
        Assert.Contains("Price + extra", text);
        Assert.Equal(13, await InvokeUseAsync(outcome.Modified!));
    }

    [Fact]
    public async Task Rename_GenericType_UpdatesReferences()
    {
        // Регрессия #138: якорь пост-проверки привязок — ОПРЕДЕЛЕНИЕ generic-типа
        // (Foo<T>), а ссылки резолвятся в КОНСТРУИРОВАННЫЕ типы (Foo<int>). SymbolEqualityComparer
        // считает их разными — без сравнения OriginalDefinition rename generic-типа
        // ложно отклонялся бы («меняет привязку»).
        const string typeA = "public class Foo<T>\n{\n    public T Item { get; set; }\n}";
        const string typeB = "public class Consumer\n{\n    public Foo<int> Make() { return new Foo<int>(); }\n}";
        var (_, solution) = CreateWorkspace(typeA, typeB);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Foo", "Bar", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public class Bar<T>", textA);
        Assert.Contains("Bar<int>", textB);
    }

    [Fact]
    public async Task Rename_GenericMethod_UpdatesReferences()
    {
        // Регрессия #138 (generic-методы): якорь — определение M<T>, вызовы M(5)
        // резолвятся в конструированный M<int>. Без сравнения OriginalDefinition
        // rename ложно отклонялся бы.
        const string a = "public class Foo\n{\n    public T M<T>(T x) { return x; }\n}";
        const string b = "public class Consumer\n{\n    public int Use() { return new Foo().M(5); }\n}";
        var (_, solution) = CreateWorkspace(a, b);

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "M", "N", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("public T N<T>(T x)", textA);
        Assert.Contains("new Foo().N(5)", textB);
    }

    [Fact]
    public async Task Rename_FieldToCollidingName_QualifiedReference_Allowed()
    {
        // Аудит #138 (страховка от ложных отказов): rename Cost → extra, когда в методе
        // есть параметр extra, но ссылка квалифицирована (Consumer.Cost) — `Consumer.extra`
        // по-прежнему указывает на поле (квалификатор типа исключает параметр). Привязка
        // сохранена, rename проходит.
        const string src =
            "public class Consumer\n{\n    private const int Cost = 10;\n    public static int Use(int extra) => Consumer.Cost + extra;\n}";
        var (_, solution) = CreateWorkspace(src, "public class Other { }");

        var outcome = await RoslynRenameCore.ApplyAsync(solution, "Cost", "extra", null, null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var text = await DocumentTextAsync(outcome.Modified!, "A.cs");
        Assert.Contains("Consumer.extra + extra", text);
    }
}