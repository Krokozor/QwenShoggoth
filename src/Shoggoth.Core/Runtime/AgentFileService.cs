using Shoggoth.Core.Agents;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Чтение файлов рабочей директории агента (UI_PLAN §B4): список и просмотр
/// содержимого. Песочница: только внутри WorkDir агента; path traversal
/// отсечён; бинарники и гигантские файлы не отдаются.
/// </summary>
public sealed class AgentFileService
{
    private const int MaxListFiles = 200;
    private const int MaxReadBytes = 64 * 1024;

    private static readonly HashSet<string> SkipDirs =
        new(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "node_modules", ".vs" };

    private readonly AgentSupervisor _supervisor;
    private readonly IAgentStore _store;

    public AgentFileService(AgentSupervisor supervisor, IAgentStore store)
    {
        _supervisor = supervisor;
        _store = store;
    }

    /// <summary>Корень файлов агента (null — рабочей директории нет).</summary>
    public string? ResolveRoot(AgentId agentId)
    {
        var session = _supervisor.Sessions.FirstOrDefault(s => s.Agent.Id == agentId);
        return session?.WorkDir;
    }

    /// <summary>Относительные пути файлов (без мусорных каталогов, кап 200).</summary>
    public IReadOnlyList<string> List(AgentId agentId)
    {
        var root = ResolveRoot(agentId);
        if (root is null || !Directory.Exists(root))
        {
            return [];
        }

        var result = new List<string>();
        Walk(root, root, result);
        return result;
    }

    private static void Walk(string root, string dir, List<string> result)
    {
        if (result.Count >= MaxListFiles)
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            result.Add(Path.GetRelativePath(root, file));
            if (result.Count >= MaxListFiles)
            {
                return;
            }
        }

        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            if (SkipDirs.Contains(Path.GetFileName(sub)))
            {
                continue;
            }

            Walk(root, sub, result);
        }
    }

    public (bool Ok, string Content, string? Error) Read(AgentId agentId, string relativePath)
    {
        var root = ResolveRoot(agentId);
        if (root is null)
        {
            return (false, "", "У агента нет рабочей директории");
        }

        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, relativePath));
        if (!IsInsideRoot(full, rootFull))
        {
            return (false, "", "Путь вне директории агента");
        }

        if (!File.Exists(full))
        {
            return (false, "", "Файл не найден");
        }

        var info = new FileInfo(full);
        if (info.Length > MaxReadBytes)
        {
            return (false, "", $"Файл слишком большой: {info.Length} байт (лимит {MaxReadBytes})");
        }

        try
        {
            // Бинарники не показываем: NUL-байт в первых 8 КБ.
            using var stream = File.OpenRead(full);
            var buffer = new byte[Math.Min(8192, info.Length)];
            if (ReadFully(stream, buffer) && buffer.AsSpan().IndexOf((byte)0) >= 0)
            {
                return (false, "", "Бинарный файл");
            }

            stream.Position = 0;
            using var reader = new StreamReader(stream);
            return (true, reader.ReadToEnd(), null);
        }
        catch (IOException ex)
        {
            return (false, "", $"Ошибка чтения: {ex.Message}");
        }
    }

    /// <summary>
    /// Чтение файла из каталога данных агента (логи detach-процессов, артефакты).
    /// Песочница: путь обязан лежать внутри agents/&lt;id&gt;/. Отличия от
    /// <see cref="Read"/>: лог пишется живым процессом (FileShare.ReadWrite),
    /// а слишком большой файл отдаётся ХВОСТОМ (лог читают с конца, а не
    /// отклоняют с ошибкой).
    /// </summary>
    public (bool Ok, string Content, string? Error) ReadDataFile(AgentId agentId, string fullPath)
    {
        string full;
        try
        {
            full = Path.GetFullPath(fullPath);
        }
        catch (Exception)
        {
            return (false, "", "Некорректный путь");
        }

        var root = Path.GetFullPath(_store.ResolveAgentPath(agentId.Value, ""));
        if (!IsInsideRoot(full, root))
        {
            return (false, "", "Путь вне каталога данных агента");
        }

        if (!File.Exists(full))
        {
            return (false, "", "Файл не найден");
        }

        var info = new FileInfo(full);
        if (info.Length == 0)
        {
            return (true, "", null);
        }

        try
        {
            // Бинарники не показываем: NUL-байт в первых 8 КБ.
            using (var probe = OpenShared(full))
            {
                var buffer = new byte[Math.Min(8192, info.Length)];
                if (ReadFully(probe, buffer) && buffer.AsSpan().IndexOf((byte)0) >= 0)
                {
                    return (false, "", "Бинарный файл");
                }
            }

            if (info.Length > MaxReadBytes)
            {
                using var tailStream = OpenShared(full);
                tailStream.Seek(-MaxReadBytes, SeekOrigin.End);
                using var tailReader = new StreamReader(tailStream);
                var tail = tailReader.ReadToEnd();
                return (
                    true,
                    $"[…хвост файла: показаны последние {MaxReadBytes / 1024} КБ из {info.Length} байт…]\n{tail}",
                    null);
            }

            using var stream = OpenShared(full);
            using var reader = new StreamReader(stream);
            return (true, reader.ReadToEnd(), null);
        }
        catch (IOException ex)
        {
            return (false, "", $"Ошибка чтения: {ex.Message}");
        }
    }

    /// <summary>
    /// Путь обязан лежать строго внутри корня. Drive-root («V:\») после
    /// GetFullPath сохраняет трейлинг-сепаратор — снимаем его перед сборкой
    /// префикса, иначе «V:\» + «\» дало бы «V:\\» и отклонило бы все
    /// относительные пути (аудит 2026-12-23; тот же дефект, что починен в
    /// ToolPaths.InsideRoot, W5-12).
    /// </summary>
    internal static bool IsInsideRoot(string full, string rootFull) =>
        full.StartsWith(
            rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Открыть файл на чтение, не мешая писателю (лог держит процесс).</summary>
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    /// <summary>
    /// Читать до заполнения буфера или EOF: один Read может вернуть меньше
    /// запрошенного, и NUL за первой порцией ушёл бы от пробы бинарника.
    /// </summary>
    private static bool ReadFully(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0)
            {
                break; // EOF
            }

            total += read;
        }

        return total == buffer.Length;
    }
}