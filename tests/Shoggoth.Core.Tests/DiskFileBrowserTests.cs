using Shoggoth.Core.IO;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Обзор диска для пикера закреплённых файлов (WORKSPACE_V2): листинг
/// (каталоги + текстовые файлы), чтение превью (лимиты, бинарники).
/// </summary>
public class DiskFileBrowserTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"shoggoth-disk-{Guid.NewGuid():N}");

    private readonly DiskFileBrowser _browser = new();

    public DiskFileBrowserTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ListDirectory_DirectoriesAndTextFiles()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "readme.md"), "# Проект");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "заметки");
        File.WriteAllText(Path.Combine(_root, "image.png"), "не текст");
        File.WriteAllText(Path.Combine(_root, "app.exe"), "бинарь");

        var (ok, entries, error) = _browser.ListDirectory(_root);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Contains(entries, e => e.Name == "docs" && e.IsDirectory);
        Assert.Contains(entries, e => e.Name == "src" && e.IsDirectory);
        Assert.Contains(entries, e => e.Name == "readme.md" && !e.IsDirectory);
        Assert.Contains(entries, e => e.Name == "notes.txt" && !e.IsDirectory);
        Assert.DoesNotContain(entries, e => e.Name == "image.png");
        Assert.DoesNotContain(entries, e => e.Name == "app.exe");
    }

    [Fact]
    public void ListDirectory_DirectoriesFirst()
    {
        Directory.CreateDirectory(Path.Combine(_root, "zeta"));
        File.WriteAllText(Path.Combine(_root, "alpha.md"), "x");

        var (ok, entries, _) = _browser.ListDirectory(_root);

        Assert.True(ok);
        Assert.Equal("zeta", entries[0].Name);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal("alpha.md", entries[1].Name);
    }

    [Fact]
    public void ListDirectory_SkipsJunkAndHiddenDirs()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        Directory.CreateDirectory(Path.Combine(_root, "node_modules"));
        Directory.CreateDirectory(Path.Combine(_root, ".secret"));
        Directory.CreateDirectory(Path.Combine(_root, "docs"));

        var (ok, entries, _) = _browser.ListDirectory(_root);

        Assert.True(ok);
        Assert.Equal("docs", Assert.Single(entries).Name);
    }

    [Fact]
    public void ListDirectory_AlphabeticalWithinGroups()
    {
        // EnumerateDirectories/Files порядок не гарантируют — листинг
        // сортируется сам (каталоги первыми, затем файлы, по алфавиту).
        Directory.CreateDirectory(Path.Combine(_root, "zeta"));
        Directory.CreateDirectory(Path.Combine(_root, "alpha"));
        File.WriteAllText(Path.Combine(_root, "b.md"), "b");
        File.WriteAllText(Path.Combine(_root, "a.md"), "a");

        var (ok, entries, _) = _browser.ListDirectory(_root);

        Assert.True(ok);
        Assert.Equal(
            ["alpha", "zeta", "a.md", "b.md"],
            entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void ListDirectory_MissingDir_Error()
    {
        var (ok, entries, error) = _browser.ListDirectory(
            Path.Combine(_root, "nope"));

        Assert.False(ok);
        Assert.Empty(entries);
        Assert.NotNull(error);
    }

    [Fact]
    public void ReadTextFile_ReturnsContent()
    {
        var path = Path.Combine(_root, "doc.md");
        File.WriteAllText(path, "# Документация\n\nВажно.");

        var (ok, content, error) = _browser.ReadTextFile(path);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal("# Документация\n\nВажно.", content);
    }

    [Fact]
    public void ReadTextFile_Binary_Rejected()
    {
        var path = Path.Combine(_root, "blob.bin");
        File.WriteAllBytes(path, [0x41, 0x00, 0x42]); // NUL в первых байтах

        var (ok, _, error) = _browser.ReadTextFile(path);

        Assert.False(ok);
        Assert.Contains("Бинарный", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTextFile_TooBig_Rejected()
    {
        var path = Path.Combine(_root, "big.txt");
        File.WriteAllText(path, new string('x', 70 * 1024)); // > 64 КБ

        var (ok, _, error) = _browser.ReadTextFile(path);

        Assert.False(ok);
        Assert.Contains("слишком большой", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTextFile_Missing_Error()
    {
        var (ok, _, error) = _browser.ReadTextFile(
            Path.Combine(_root, "nope.md"));

        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public void IsTextFile_ExtensionsAndNames()
    {
        Assert.True(DiskFileBrowser.IsTextFile(@"C:\a\b.md"));
        Assert.True(DiskFileBrowser.IsTextFile(@"C:\a\b.txt"));
        Assert.True(DiskFileBrowser.IsTextFile(@"C:\a\b.cs"));
        Assert.True(DiskFileBrowser.IsTextFile(@"C:\a\b.json"));
        Assert.True(DiskFileBrowser.IsTextFile(@"C:\a\.gitignore"));
        Assert.True(DiskFileBrowser.IsTextFile(@"C:\a\Dockerfile"));
        Assert.False(DiskFileBrowser.IsTextFile(@"C:\a\b.png"));
        Assert.False(DiskFileBrowser.IsTextFile(@"C:\a\b.exe"));
        Assert.False(DiskFileBrowser.IsTextFile(@"C:\a\b.dll"));
    }

    [Fact]
    public void GetDrives_DoesNotThrow()
    {
        // Состав дисков окружению принадлежит — проверяем только отсутствие
        // исключений и формат (буква + двоеточие) для готовых дисков.
        var drives = _browser.GetDrives();
        Assert.All(drives, d => Assert.Matches(@"^[A-Za-z]:\\?$", d));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}
