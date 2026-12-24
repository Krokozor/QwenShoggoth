using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Файловые тулзы (DESIGN.md §18): read/write/edit/grep — капы, EOL-нормализация,
/// песочница путей, skip-директории, attachment при обрезке grep.
/// </summary>
public class FileToolsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_filetools_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly ToolLimitsOptions _limits = new();
    private readonly ToolContext _context;

    public FileToolsTests()
    {
        Directory.CreateDirectory(_root);
        _context = new ToolContext { AgentId = AgentId.New(), WorkDir = _root };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    // ── read_file ────────────────────────────────────────────────────────

    [Fact]
    public async Task ReadFile_NumberedLines()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "one\ntwo\nthree");
        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"a.txt"}""", _context);

        Assert.Contains("1: one", result);
        Assert.Contains("2: two", result);
        Assert.Contains("3: three", result);
        Assert.Contains("из 3", result);
    }

    [Fact]
    public async Task ReadFile_BiggerThanWholeThreshold_RequiresRange()
    {
        // > 8 КБ дефолтного порога, много строк — чтобы диапазон был виден.
        var big = string.Join("\n", Enumerable.Range(1, 2000).Select(i => $"line {i} xxxxxxxxxx"));
        await File.WriteAllTextAsync(Path.Combine(_root, "big.txt"), big);

        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"big.txt"}""", _context);
        Assert.Contains("слишком большой", result);
        Assert.Contains("offset", result);

        var ranged = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"big.txt","offset":1,"limit":2}""", _context);
        Assert.Contains("строки 1-2", ranged);
        Assert.Contains("из 2000", ranged);
    }

    [Fact]
    public async Task ReadFile_LongLine_TruncatedWithHint()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "min.txt"), new string('y', 1000));
        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"min.txt"}""", _context);

        Assert.Contains("[+600 симв.]", result); // 1000 - 400 (MaxLineChars)
    }

    [Fact]
    public async Task ReadFile_Binary_Refused()
    {
        await File.WriteAllBytesAsync(
            Path.Combine(_root, "bin.dat"), [0x41, 0x00, 0x42, 0x00]);
        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"bin.dat"}""", _context);

        Assert.Contains("бинарный", result);
    }

    [Fact]
    public async Task ReadFile_Traversal_OutsideWorkDir_Refused()
    {
        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"../evil.txt"}""", _context);

        Assert.Contains("вне рабочей директории", result);
    }

    [Fact]
    public async Task ReadFile_NoWorkDir_RelativePath_Error()
    {
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"a.txt"}""", context);

        Assert.Contains("нет рабочей директории", result);
    }

    // ── write_file ───────────────────────────────────────────────────────

    [Fact]
    public async Task WriteFile_CreatesDirectories_AndWrites()
    {
        var result = await new WriteFileTool().ExecuteAsync(
            """{"path":"sub/dir/f.txt","content":"привет"}""", _context);

        Assert.Contains("Записано", result);
        Assert.Equal("привет", await File.ReadAllTextAsync(Path.Combine(_root, "sub/dir/f.txt")));
    }

    [Fact]
    public async Task WriteFile_MissingContent_Error_NotEmptyOverwrite()
    {
        // Отсутствие content — ошибка, а не молчаливая порча файла пустым.
        await File.WriteAllTextAsync(Path.Combine(_root, "keep.txt"), "важное содержимое");
        var result = await new WriteFileTool().ExecuteAsync(
            """{"path":"keep.txt"}""", _context);

        Assert.Contains("Error", result);
        Assert.Equal("важное содержимое", await File.ReadAllTextAsync(Path.Combine(_root, "keep.txt")));
    }

    [Fact]
    public async Task WriteFile_EmptyContent_ExplicitTruncateAllowed()
    {
        // Пустая строка — легальная явная перезапись (отличие от «параметра нет»).
        await File.WriteAllTextAsync(Path.Combine(_root, "trunc.txt"), "старое");
        var result = await new WriteFileTool().ExecuteAsync(
            """{"path":"trunc.txt","content":""}""", _context);

        Assert.Contains("Записано 0 симв.", result);
        Assert.Equal("", await File.ReadAllTextAsync(Path.Combine(_root, "trunc.txt")));
    }

    [Fact]
    public async Task WriteFile_RootChangedDuringCall_FailsNothingWritten()
    {
        // #123: корень проекта сменился во время вызова — не пишем в старую
        // папку, не создаём директории, честный отказ (агент повторит от нового
        // корня). Резолвер: первое чтение (корень на старте вызова) — root,
        // последующие (середина вызова) — other.
        var root = Path.Combine(_root, "race-root");
        var other = Path.Combine(_root, "race-other");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(other);
        var calls = 0;
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDirResolver = () => ++calls == 1 ? root : other,
        };

        var result = await new WriteFileTool().ExecuteAsync(
            """{"path":"x.txt","content":"hi"}""", context);

        Assert.Contains("корень проекта сменился", result);
        Assert.False(File.Exists(Path.Combine(root, "x.txt")));
        Assert.False(File.Exists(Path.Combine(other, "x.txt")));
    }

    // ── #123: смена корня посреди вызова (инвалидация) ──────────────────────

    [Fact]
    public void CaptureRoot_ReturnsCurrentWorkDir()
    {
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = "/some/root" };
        Assert.Equal("/some/root", context.CaptureRoot());
    }

    [Fact]
    public void RootMismatch_NoChange_ReturnsNull()
    {
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = "/root" };
        var captured = context.CaptureRoot();
        Assert.Null(context.RootMismatch(captured));
    }

    [Fact]
    public void RootMismatch_RootChanged_ReturnsError()
    {
        var current = "/root";
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDirResolver = () => current,
        };
        var captured = context.CaptureRoot(); // /root
        current = "/new-root";               // корень уехал
        var mismatch = context.RootMismatch(captured);
        Assert.NotNull(mismatch);
        Assert.Contains("корень проекта сменился", mismatch);
        Assert.Contains("/root", mismatch);
        Assert.Contains("/new-root", mismatch);
    }

    [Fact]
    public void RootMismatch_BothNull_ReturnsNull()
    {
        // Корня нет и на старте, и сейчас — это не «смена», а отсутствие корня.
        var context = new ToolContext { AgentId = AgentId.New() };
        var captured = context.CaptureRoot(); // null
        Assert.Null(context.RootMismatch(captured));
    }

    [Fact]
    public async Task ReadFile_RootChangedDuringCall_FailsNoContent()
    {
        // #123: корень сменился во время вызова — не отдаём контент от старого
        // корня. Файл лежит в other (корень, который использует Resolve), чтобы
        // read_file дошёл до сверки корня, а не упёрся в «файл не найден».
        var root = Path.Combine(_root, "read-race-root");
        var other = Path.Combine(_root, "read-race-other");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(other);
        await File.WriteAllTextAsync(Path.Combine(other, "secret.txt"), "секретный контент");
        var calls = 0;
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDirResolver = () => ++calls == 1 ? root : other,
        };

        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"secret.txt"}""", context);

        Assert.Contains("корень проекта сменился", result);
        Assert.DoesNotContain("секретный контент", result);
    }

    [Fact]
    public async Task Grep_RootChangedDuringCall_Fails()
    {
        // #123: корень сменился во время обхода — не отдаём результаты от
        // старого корня. Обход идёт от снапшота (root), сверка — с живым (other).
        var root = Path.Combine(_root, "grep-race-root");
        var other = Path.Combine(_root, "grep-race-other");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(other);
        await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "hello world");
        var calls = 0;
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDirResolver = () => ++calls == 1 ? root : other,
        };

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"hello"}""", context);

        Assert.Contains("корень проекта сменился", result);
    }

    // ── edit_file ────────────────────────────────────────────────────────

    [Fact]
    public async Task EditFile_ExactSingleMatch_Replaced()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "e.txt"), "foo bar foo");
        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"e.txt","old_string":"foo bar","new_string":"BAZ"}""", _context);

        Assert.Contains("Отредактировано", result);
        Assert.Equal("BAZ foo", await File.ReadAllTextAsync(Path.Combine(_root, "e.txt")));
    }

    [Fact]
    public async Task EditFile_MultipleMatches_Error()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "e.txt"), "aaa bbb aaa");
        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"e.txt","old_string":"aaa","new_string":"x"}""", _context);

        Assert.Contains("встречается 2 раз", result);
    }

    [Fact]
    public async Task EditFile_NotFound_Error()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "e.txt"), "abc");
        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"e.txt","old_string":"zzz","new_string":"x"}""", _context);

        Assert.Contains("не найден", result);
    }

    [Fact]
    public async Task EditFile_CrlfFile_LfOldString_MatchesAndKeepsCrlf()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "crlf.txt"), "line1\r\nline2\r\nline3");
        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"crlf.txt","old_string":"line1\nline2","new_string":"LINE1\nLINE2"}""",
            _context);

        Assert.Contains("Отредактировано", result);
        var content = await File.ReadAllTextAsync(Path.Combine(_root, "crlf.txt"));
        Assert.Contains("LINE1\r\nLINE2", content); // доминирующий EOL сохранён
    }

    [Fact]
    public async Task EditFile_TooLarge_RejectedBeforeRead()
    {
        // Аудит (OOM-защита): файл крупнее лимита отклоняется ДО ReadAllBytes.
        // Лимит опускаем до 1 КБ, чтобы не плодить в тесте гигабайтный файл.
        var limits = new ToolLimitsOptions();
        limits.ReadFile.MaxFileBytes = 1024;
        await File.WriteAllTextAsync(
            Path.Combine(_root, "huge.txt"), new string('x', 4096));

        var result = await new EditFileTool(limits).ExecuteAsync(
            """{"path":"huge.txt","old_string":"x","new_string":"y"}""", _context);

        Assert.Contains("слишком большой", result);
        // Файл не тронут: правка отклонена до чтения.
        Assert.Equal(4096, (await File.ReadAllTextAsync(Path.Combine(_root, "huge.txt"))).Length);
    }

    // ── grep ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Grep_FindsMatches_WithPathAndLine()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "hello world");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "b.cs"), "int hello = 1;");

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"hello"}""", _context);

        Assert.Contains("a.txt:1:", result);
        Assert.Contains("b.cs:1:", result); // #121: путь абсолютный — подстрока «b.cs:1:» всё равно присутствует
    }

    [Fact]
    public async Task Grep_IncludeFilter_NormalizesBarePattern()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "hello world");
        await File.WriteAllTextAsync(Path.Combine(_root, "b.cs"), "hello csharp");

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"hello","include":"*.cs"}""", _context);

        Assert.Contains("b.cs", result);
        Assert.DoesNotContain("a.txt", result);
    }

    [Fact]
    public async Task Grep_SkipsBuildDirectories()
    {
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        await File.WriteAllTextAsync(Path.Combine(_root, "bin", "junk.txt"), "hello");
        await File.WriteAllTextAsync(Path.Combine(_root, "ok.txt"), "hello");

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"hello"}""", _context);

        Assert.Contains("ok.txt", result);
        Assert.DoesNotContain("junk.txt", result);
    }

    [Fact]
    public async Task Grep_NoMatches()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "nothing here");
        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"zzz"}""", _context);

        Assert.Equal("no matches", result);
    }

    [Fact]
    public async Task Grep_Truncated_FullListGoesToAttachment()
    {
        // 150 совпадений при капе MaxMatches=100 → превью + attachment.
        // #121: пути в превью абсолютные и длиннее, дефолтный MaxOutputChars (8К)
        // срабатывает раньше MaxMatches — снимаем его, чтобы тест по-прежнему
        // проверял кап по числу совпадений, а не по символам.
        _limits.Grep.MaxOutputChars = -1;
        var lines = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"match line {i}"));
        await File.WriteAllTextAsync(Path.Combine(_root, "many.txt"), lines);

        string? savedContent = null;
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDir = _root,
            SaveAttachment = content =>
            {
                savedContent = content;
                return "C:\\fake\\attachment.txt";
            },
        };

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"match line"}""", context);

        Assert.Contains("показано 100 из 150", result);
        Assert.Contains("C:\\fake\\attachment.txt", result);
        Assert.NotNull(savedContent);
        Assert.Equal(150, savedContent!.TrimEnd('\n').Split('\n').Length);
    }

    [Fact]
    public async Task Grep_NoWorkDir_Error()
    {
        var context = new ToolContext { AgentId = AgentId.New() };
        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"x"}""", context);

        Assert.Contains("нет рабочей директории", result);
    }

    // ── -1 = без лимита (капы контекста выключены настройкой) ─────────────

    [Fact]
    public async Task ReadFile_UnlimitedCaps_NoTruncation()
    {
        // 400 строк × ~110 симв. ≈ 45 КБ — крупнее дефолтных капов (8 КБ
        // «читать целиком» и 32 КБ вывод). Оба капа в -1 → файл читается
        // целиком и без обрезки.
        _limits.ReadFile.MaxWholeFileBytes = -1;
        _limits.ReadFile.MaxOutputChars = -1;
        var lines = string.Join("\n", Enumerable.Range(1, 400).Select(i => $"line {i} " + new string('x', 100)));
        await File.WriteAllTextAsync(Path.Combine(_root, "wide.txt"), lines);

        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"wide.txt"}""", _context);

        Assert.DoesNotContain("слишком большой", result);
        Assert.DoesNotContain("лимит вывода", result);
        Assert.Contains("line 400", result);
    }

    [Fact]
    public async Task ReadFile_MaxLineCharsMinusOne_NoLineTruncation()
    {
        _limits.ReadFile.MaxLineChars = -1;
        await File.WriteAllTextAsync(Path.Combine(_root, "min.txt"), new string('y', 1000));

        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"min.txt"}""", _context);

        Assert.DoesNotContain("симв.]", result); // нет пометки обрезки
        Assert.Contains(new string('y', 1000), result);
    }

    [Fact]
    public async Task ReadFile_DefaultLimitMinusOne_ReadsAllLines()
    {
        _limits.ReadFile.DefaultLimit = -1;
        var lines = string.Join("\n", Enumerable.Range(1, 50).Select(i => $"line {i}"));
        await File.WriteAllTextAsync(Path.Combine(_root, "range.txt"), lines);

        // offset без limit → все строки до конца файла.
        var result = await new ReadFileTool(_limits).ExecuteAsync(
            """{"path":"range.txt","offset":40}""", _context);

        Assert.Contains("строки 40-50", result);
        Assert.Contains("из 50", result);
    }

    [Fact]
    public async Task Grep_MaxMatchesMinusOne_AllMatchesInPreview()
    {
        _limits.Grep.MaxMatches = -1;
        _limits.Grep.MaxOutputChars = -1;
        var lines = string.Join("\n", Enumerable.Range(0, 150).Select(i => $"match line {i}"));
        await File.WriteAllTextAsync(Path.Combine(_root, "many.txt"), lines);

        string? saved = null;
        var context = new ToolContext
        {
            AgentId = AgentId.New(),
            WorkDir = _root,
            SaveAttachment = content =>
            {
                saved = content;
                return "C:\\fake\\attachment.txt";
            },
        };

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"match line"}""", context);

        // Нет обрезки → нет ни пометки «показано N из M», ни артефакта.
        Assert.DoesNotContain("показано", result);
        Assert.Null(saved);
        Assert.Contains("match line 149", result);
    }

    [Fact]
    public async Task Grep_MaxLineCharsMinusOne_NoTrim()
    {
        _limits.Grep.MaxLineChars = -1;
        await File.WriteAllTextAsync(Path.Combine(_root, "long.txt"), "hit " + new string('z', 500));

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"hit"}""", _context);

        Assert.DoesNotContain("…", result);
        Assert.Contains(new string('z', 500), result);
    }

    // ── W5-5 (волна 5): бинарники не сканируются ──────────────────────────

    [Fact]
    public async Task Grep_BinaryFile_Skipped()
    {
        await File.WriteAllBytesAsync(
            Path.Combine(_root, "blob.dll"),
            [0x4D, 0x5A, 0x00, 0x00, 0x00, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o', 0x00]);
        await File.WriteAllTextAsync(Path.Combine(_root, "text.cs"), "int hello = 1;");

        var result = await new GrepTool(_limits).ExecuteAsync(
            """{"pattern":"hello"}""", _context);

        Assert.Contains("text.cs", result);
        Assert.DoesNotContain("blob.dll", result);
    }

    // ── W5-9 (волна 5): BOM/кодировка сохраняются при правке ──────────────

    [Fact]
    public async Task EditFile_Utf8Bom_Preserved()
    {
        var path = Path.Combine(_root, "bom.csproj");
        await File.WriteAllBytesAsync(path,
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("<Project>foo</Project>")]);

        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"bom.csproj","old_string":"foo","new_string":"bar"}""", _context);

        Assert.Contains("Отредактировано", result);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal(0xEF, bytes[0]); // BOM на месте
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
        Assert.Contains("bar", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public async Task EditFile_Utf16Le_Preserved()
    {
        var path = Path.Combine(_root, "wide.txt");
        await File.WriteAllBytesAsync(path,
            Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("привет мир")).ToArray());

        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"wide.txt","old_string":"мир","new_string":"пока"}""", _context);

        Assert.Contains("Отредактировано", result);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal(0xFF, bytes[0]); // UTF-16 LE BOM на месте
        Assert.Equal(0xFE, bytes[1]);
        Assert.Contains("привет пока", Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
    }

    [Fact]
    public async Task EditFile_NoBom_StaysWithoutBom()
    {
        var path = Path.Combine(_root, "plain.txt");
        await File.WriteAllTextAsync(path, "до", new UTF8Encoding(false));

        var result = await new EditFileTool().ExecuteAsync(
            """{"path":"plain.txt","old_string":"до","new_string":"после"}""", _context);

        Assert.Contains("Отредактировано", result);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal("после", Encoding.UTF8.GetString(bytes));
    }

    // ── W5-12 (волна 5): drive-root WorkDir ───────────────────────────────

    [Fact]
    public void ToolPaths_DriveRootWorkDir_RelativePathAllowed()
    {
        // WorkDir = корень диска («C:\»): Path.GetFullPath оставляет трейлинг-
        // сепаратор, старый код давал «C:\\» + путь и отклонял всё.
        var driveRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = driveRoot };

        var (full, error) = ToolPaths.Resolve(context, "foo.txt");

        Assert.Null(error);
        Assert.Equal(Path.Combine(driveRoot, "foo.txt"), full);
    }

    [Fact]
    public void ToolPaths_DriveRootWorkDir_Display_Absolute()
    {
        // #121: Display всегда абсолютный — drive-root WorkDir больше не даёт
        // относительный путь (раньше здесь проверялся относительный вариант).
        var driveRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = driveRoot };
        var fullPath = Path.Combine(driveRoot, "dir", "foo.txt");

        var display = ToolPaths.Display(context, fullPath);

        Assert.Equal(Path.GetFullPath(fullPath), display);
    }

    [Fact]
    public void ToolPaths_SimilarPrefix_NotInside()
    {
        // WorkDir «…\a» не должен матчить «…\ab» (префикс-без-сепаратора).
        var root = Path.Combine(_root, "a");
        Directory.CreateDirectory(root);
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = root };

        var (full, error) = ToolPaths.Resolve(context, @"..\ab\evil.txt");

        Assert.NotNull(error);
        Assert.Contains("вне рабочей директории", error);
    }
}