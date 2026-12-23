using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Shoggoth.Core.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// RoslynMoveTypeCore — ядро переноса типа (файл/namespace), порт QP
/// CSharpMoveTypeCoreTests. Тесты на in-memory AdhocWorkspace: живое солюшен не
/// трогаем (move в тестах — деструктивная операция). Покрыто: простой перенос +
/// using в ссылках, переписывание квалификаторов OldNs.Type, сохранение соседей
/// в старом файле, отказ от вложенного типа, отказ при коллизии в целевом
/// namespace.
/// </summary>
public sealed class RoslynMoveTypeCoreTests
{
    // In-memory-документы не имеют реальных путей: root — любая папка,
    // используется только для резолва/форматирования путей в ядре.
    private static readonly string TestRoot = Path.GetTempPath();

    private static (AdhocWorkspace Workspace, Solution Solution) CreateWorkspace(params (string Name, string Source)[] files)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId("Test");
        var solution = workspace.CurrentSolution
            .AddProject(projectId, "Test", "Test", "C#");
        foreach (var (name, source) in files)
        {
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId, name), name, SourceText.From(source));
        }
        // BCL-референсы: без них int/object дают CS0518-шум и диагностика
        // до/после move становится недостоверной.
        var coreLib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var systemRuntime = MetadataReference.CreateFromFile(
            Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"));
        solution = solution
            .AddMetadataReference(projectId, coreLib)
            .AddMetadataReference(projectId, systemRuntime);
        workspace.TryApplyChanges(solution);
        return (workspace, solution);
    }

    private static Document? FindDocument(Solution solution, string name)
    {
        // In-memory документ: FilePath пуст, имя — в Name.
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (string.Equals(document.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return document;
                }
            }
        }
        return null;
    }

    private static async Task<string> DocumentTextAsync(Solution solution, string name)
    {
        var document = FindDocument(solution, name);
        Assert.NotNull(document);
        var text = await document!.GetTextAsync();
        return text.ToString();
    }

    [Fact]
    public async Task Move_Simple_AddsUsingToReferencingFile()
    {
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n        public int Bar { get; set; }\n    }\n}";
        const string b = "using Ns1;\n\npublic class Consumer\n{\n    public Foo Make() { return new Foo(); }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a), ("B.cs", b));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        var textC = await DocumentTextAsync(outcome.Modified!, "C.cs");
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.DoesNotContain("class Foo", textA);
        Assert.Contains("namespace Ns2", textC);
        Assert.Contains("public class Foo", textC);
        Assert.Contains("using Ns2;", textB); // неквалифицированная ссылка — using добавлен
    }

    [Fact]
    public async Task Move_TargetFileExistsOnDisk_Rejected_NothingChanged()
    {
        // Регрессия T-6: проверка «target file already exists» смотрела только в
        // solution — существующий файл на диске, не входящий в solution,
        // перезаписывался молча (пробная компиляция его не видит).
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n}";
        const string b = "public class Consumer\n{\n    public Ns1.Foo Make() { return new Ns1.Foo(); }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a), ("B.cs", b));
        var targetDir = Path.Combine(Path.GetTempPath(), "shoggoth_mt_target_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, "C.cs");
        await File.WriteAllTextAsync(target, "PREEXISTING CONTENT");

        try
        {
            var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, target, "Ns2", TestRoot, CancellationToken.None);

            Assert.NotNull(outcome.Error);
            Assert.Contains("already exists on disk", outcome.Error);
            Assert.Equal("PREEXISTING CONTENT", await File.ReadAllTextAsync(target));
        }
        finally
        {
            Directory.Delete(targetDir, recursive: true);
        }
    }

    [Fact]
    public async Task Move_QualifiedReferences_RewritesNamespacePrefix()
    {
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n}";
        const string b = "public class Consumer\n{\n    public Ns1.Foo Make() { return new Ns1.Foo(); }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a), ("B.cs", b));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("Ns2.Foo Make()", textB);
        Assert.Contains("new Ns2.Foo()", textB);
        Assert.DoesNotContain("Ns1.Foo", textB);
    }

    [Fact]
    public async Task Move_OldFileKeepsOtherTypes()
    {
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n\n    public class Baz\n    {\n        public Foo F { get; set; } = null!;\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textA = await DocumentTextAsync(outcome.Modified!, "A.cs");
        Assert.Contains("class Baz", textA); // сосед остался
        Assert.DoesNotContain("class Foo", textA);
        Assert.Contains("using Ns2;", textA); // Baz ссылается на Foo — using добавлен
    }

    [Fact]
    public async Task Move_NestedType_Rejected()
    {
        const string a = "namespace Ns1\n{\n    public class Outer\n    {\n        public class Foo { }\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("nested", outcome.Error);
    }

    [Fact]
    public async Task Move_PartialType_Rejected()
    {
        const string a = "namespace Ns1\n{\n    public partial class Foo\n    {\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("partial", outcome.Error);
    }

    [Fact]
    public async Task Move_CollisionInTargetNamespace_RejectedByCompiler()
    {
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n}";
        const string d = "namespace Ns2\n{\n    public class Foo\n    {\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a), ("D.cs", d));

        // Два Foo — disambiguation по файлу, потом коллизия в целевом namespace.
        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", "A.cs", "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("Move rejected", outcome.Error);
    }

    [Fact]
    public async Task Move_SameFileAndNamespace_NothingToDo()
    {
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "A.cs", "Ns1", TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("nothing to do", outcome.Error);
    }

    [Fact]
    public async Task Move_SameFileDifferentNamespace_Rejected()
    {
        // Смена namespace внутри того же файла не поддерживается: тип нельзя
        // «перенести в себя» — иначе он бы просто исчез (из файла — да, а в
        // новый файл не записать). Честный отказ вместо тихой потери.
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "A.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("same file", outcome.Error);
    }

    [Fact]
    public async Task Move_NamespacePrefixCollision_UsingStillAdded()
    {
        // «namespace Ns1» не должен считаться объявлением «namespace Ns1Extended»
        // (подстрока): иначе using не вставился бы и сборка бы упала.
        const string a = "namespace Ns2\n{\n    public class Foo\n    {\n    }\n}";
        const string b = "namespace Ns1Extended\n{\n    using Ns2;\n\n    public class Consumer\n    {\n        public Foo Make() { return new Foo(); }\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a), ("B.cs", b));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "C.cs", "Ns1", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textB = await DocumentTextAsync(outcome.Modified!, "B.cs");
        Assert.Contains("using Ns1;", textB);
    }

    [Fact]
    public async Task Move_NotFound_ReturnsError()
    {
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n    }\n}";
        var (_, solution) = CreateWorkspace(("A.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "NoSuchType", null, "C.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.NotNull(outcome.Error);
        Assert.Contains("not found", outcome.Error);
    }

    // ── Аудит #139: строковые литералы не трогаются ──────────────────────────

    [Fact]
    public async Task MoveType_StringLiteral_NotReplaced()
    {
        // Аудит #139: «Old.Foo» внутри строкового литерала — данные, а не ссылка
        // на тип. При переносе типа литерал должен остаться нетронутым, а ссылка
        // в коде — переписаться.
        const string a = "namespace Old\n{\n    public class Foo\n    {\n        public int Get() => 5;\n    }\n}";
        const string b = "public class Consumer\n{\n    public static string Use() => \"Old.Foo\" + new Old.Foo().Get();\n}";
        var (_, solution) = CreateWorkspace(("Source.cs", a), ("Consumer.cs", b));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "Moved.cs", "Modern", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textB = await DocumentTextAsync(outcome.Modified!, "Consumer.cs");
        Assert.Contains("\"Old.Foo\"", textB);      // литерал цел
        Assert.Contains("new Modern.Foo()", textB); // ссылка переписана
    }

    [Fact]
    public async Task MoveType_Comment_NotReplaced()
    {
        // Аудит #139: комментарий — тоже не-код; «Old.Foo» внутри него не переписывается.
        const string a = "namespace Old\n{\n    public class Foo\n    {\n    }\n}";
        const string b = "// see Old.Foo for details\npublic class Consumer\n{\n    public Old.Foo Make() { return new Old.Foo(); }\n}";
        var (_, solution) = CreateWorkspace(("Source.cs", a), ("Consumer.cs", b));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "Moved.cs", "Modern", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textB = await DocumentTextAsync(outcome.Modified!, "Consumer.cs");
        Assert.Contains("// see Old.Foo for details", textB); // комментарий цел
        Assert.Contains("new Modern.Foo()", textB);           // ссылка переписана
    }

    // ── Аудит #140: полное имя namespace при вложенных объявлениях ───────────

    [Fact]
    public async Task MoveType_NestedNamespace_KeepsFullName()
    {
        // Аудит #140: для вложенных «namespace Outer { namespace Inner {» перенос без
        // new_namespace должен сохранить полное имя Outer.Inner.Foo (а не урезать до Inner.Foo).
        const string a = "namespace Outer\n{\n    namespace Inner\n    {\n        public class Foo\n        {\n        }\n    }\n}";
        var (_, solution) = CreateWorkspace(("Source.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "Moved.cs", null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Equal("Outer.Inner", outcome.OldNamespace);
        Assert.Equal("Outer.Inner", outcome.NewNamespace);
        var textMoved = await DocumentTextAsync(outcome.Modified!, "Moved.cs");
        Assert.Contains("Outer.Inner", textMoved);
    }

    [Fact]
    public async Task MoveType_CompoundNamespace_KeepsFullName()
    {
        // Составная запись «namespace Outer.Inner {» — то же полное имя сохраняется.
        const string a = "namespace Outer.Inner\n{\n    public class Foo\n    {\n    }\n}";
        var (_, solution) = CreateWorkspace(("Source.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "Moved.cs", null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Equal("Outer.Inner", outcome.OldNamespace);
        var textMoved = await DocumentTextAsync(outcome.Modified!, "Moved.cs");
        Assert.Contains("Outer.Inner", textMoved);
    }

    [Fact]
    public async Task MoveType_FileScopedNamespace_KeepsFullName()
    {
        // Файловая запись «namespace Outer.Inner;» — то же полное имя сохраняется.
        const string a = "namespace Outer.Inner;\n\npublic class Foo\n{\n}\n";
        var (_, solution) = CreateWorkspace(("Source.cs", a));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "Moved.cs", null, TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Equal("Outer.Inner", outcome.OldNamespace);
        var textMoved = await DocumentTextAsync(outcome.Modified!, "Moved.cs");
        Assert.Contains("Outer.Inner", textMoved);
    }

    [Fact]
    public async Task MoveType_UsingInComment_NotTreatedAsExistingUsing()
    {
        // Аудит #139 (дополнение): «using Ns2;» внутри комментария — не директива.
        // Проверка hasUsing не должна принимать её за существующий using и пропускать
        // вставку настоящего «using Ns2;» — иначе неквалифицированная ссылка не
        // скомпилируется и move ложно отклонится.
        const string a = "namespace Ns1\n{\n    public class Foo\n    {\n        public int Get() => 5;\n    }\n}";
        const string b = "using Ns1;\n// using Ns2;\npublic class Consumer\n{\n    public Foo Make() { return new Foo(); }\n}";
        var (_, solution) = CreateWorkspace(("Source.cs", a), ("Consumer.cs", b));

        var outcome = await RoslynMoveTypeCore.ApplyAsync(solution, "Foo", null, "Moved.cs", "Ns2", TestRoot, CancellationToken.None);

        Assert.Null(outcome.Error);
        var textB = await DocumentTextAsync(outcome.Modified!, "Consumer.cs");
        // Два вхождения: одно в комментарии, второе — настоящая директива.
        // Простой Contains не годился бы: комментарий уже содержит подстроку.
        Assert.Equal(2, textB.Split(["using Ns2;"], StringSplitOptions.None).Length - 1);
    }
}