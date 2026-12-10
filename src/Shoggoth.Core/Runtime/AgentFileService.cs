using Shoggoth.Core.Agents;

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

    public AgentFileService(AgentSupervisor supervisor) => _supervisor = supervisor;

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
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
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
            var read = stream.Read(buffer);
            if (buffer.AsSpan(0, read).IndexOf((byte)0) >= 0)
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
}