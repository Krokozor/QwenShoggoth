namespace Shoggoth.Core.IO;

/// <summary>
/// Обзор диска для пикера закреплённых файлов (WORKSPACE_V2): каталоги +
/// ТЕКСТОВЫЕ файлы, чтение текста для превью в модальном окне. Потребитель —
/// UI (PinFileModal): документация проекта пинится с диска, а не из workdir
/// агента. Песочницы нет (это локальный инструмент владельца), но есть
/// капилы: список — без мусорных каталогов, чтение — лимит байт + отсечение
/// бинарников (NUL-байт в первых 8 КБ, как AgentFileService).
/// </summary>
public sealed class DiskFileBrowser
{
    private const int MaxReadBytes = 64 * 1024;
    private const int MaxEntries = 1000;

    /// <summary>Каталоги, которые не показываем в листинге (мусор/шум).</summary>
    private static readonly HashSet<string> SkipDirs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "bin", "obj", "node_modules", ".vs", ".idea", ".vscode",
        };

    /// <summary>Расширения текстовых файлов (пикер показывает только их).</summary>
    private static readonly HashSet<string> TextExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Документация и текст
            ".md", ".markdown", ".txt", ".rst", ".adoc", ".org",
            // Код
            ".cs", ".csproj", ".sln", ".slnx", ".props", ".targets", ".razor",
            ".py", ".rs", ".go", ".java", ".kt", ".c", ".h", ".cpp", ".hpp", ".cc",
            ".js", ".jsx", ".ts", ".tsx", ".css", ".scss", ".html", ".htm",
            ".sh", ".ps1", ".bat", ".cmd", ".sql",
            // Конфиги и данные
            ".json", ".xml", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".config",
            ".env", ".csv", ".tsv", ".log", ".editorconfig",
        };

    /// <summary>Имена файлов без расширения, которые считаем текстовыми.</summary>
    private static readonly HashSet<string> TextFileNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".gitignore", ".gitattributes", "dockerfile", "makefile",
            "license", "readme", "notice", "changelog",
        };

    /// <summary>Запись листинга: каталог или текстовый файл.</summary>
    public sealed record DiskEntry(
        string Name,
        string FullPath,
        bool IsDirectory,
        long SizeBytes);

    /// <summary>Готовые к чтению диски (буквы с носителями).</summary>
    public IReadOnlyList<string> GetDrives()
    {
        try
        {
            return DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => d.Name)
                .ToList();
        }
        catch (Exception)
        {
            // Служебные сбои (удалённые диски и т.п.) — пустой список.
            return [];
        }
    }

    /// <summary>
    /// Листинг каталога: каталоги первыми (алфавит), затем текстовые файлы
    /// (алфавит). Скрытые каталоги и мусорные (SkipDirs) пропускаются.
    /// </summary>
    public (bool Ok, IReadOnlyList<DiskEntry> Entries, string? Error) ListDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, [], "Путь не задан");
        }

        try
        {
            if (!Directory.Exists(path))
            {
                return (false, [], $"Каталог не найден: {path}");
            }

            // EnumerateDirectories/Files порядок НЕ гарантируют — сортируем
            // сами (контракт: каталоги первыми, затем файлы, по алфавиту).
            var dirs = new List<DiskEntry>();
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.') || SkipDirs.Contains(name))
                {
                    continue;
                }

                dirs.Add(new DiskEntry(name, dir, true, 0));
            }

            var files = new List<DiskEntry>();
            foreach (var file in Directory.EnumerateFiles(path))
            {
                if (!IsTextFile(file))
                {
                    continue;
                }

                var info = new FileInfo(file);
                files.Add(new DiskEntry(info.Name, info.FullName, false, info.Length));
            }

            dirs.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            files.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var entries = dirs.Concat(files).Take(MaxEntries).ToList();
            return (true, entries, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, [], $"Ошибка чтения каталога: {ex.Message}");
        }
    }

    /// <summary>
    /// Чтение текстового файла для превью: лимит <see cref="MaxReadBytes"/>,
    /// бинарники отсекаются NUL-байтом в первых 8 КБ.
    /// </summary>
    public (bool Ok, string Content, string? Error) ReadTextFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, "", "Путь не задан");
        }

        try
        {
            if (!File.Exists(path))
            {
                return (false, "", "Файл не найден");
            }

            var info = new FileInfo(path);
            if (info.Length > MaxReadBytes)
            {
                return (false, "",
                    $"Файл слишком большой: {info.Length} байт (лимит {MaxReadBytes / 1024} КБ)");
            }

            // Бинарники не показываем: NUL-байт в первых 8 КБ.
            using var stream = File.OpenRead(path);
            var buffer = new byte[Math.Min(8192, info.Length)];
            var read = stream.Read(buffer);
            if (buffer.AsSpan(0, read).IndexOf((byte)0) >= 0)
            {
                return (false, "", "Бинарный файл");
            }

            stream.Position = 0;
            using var reader = new StreamReader(stream);
            return (true, reader.ReadToEnd(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, "", $"Ошибка чтения: {ex.Message}");
        }
    }

    /// <summary>Текстовый ли файл (расширение из whitelist либо имя из TextFileNames).</summary>
    public static bool IsTextFile(string path)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(path);
        return TextExtensions.Contains(extension) || TextFileNames.Contains(name);
    }
}
