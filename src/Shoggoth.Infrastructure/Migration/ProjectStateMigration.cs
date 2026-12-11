using Shoggoth.Core.Git;
using Shoggoth.Core.Projects;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Migration;

/// <summary>
/// Одноразовая миграция на проектный layout (PROJECTS.md, волна 1):
/// data/{board,agents,…} → data/projects/default/, data/workspaces/&lt;task&gt; →
/// data/workspaces/default/&lt;task&gt;. Прецедент: LegacyStateMigration (C-1).
///
/// Отличие от C-1: миграция НЕ best-effort — сбой бросается наружу (план:
/// «сбой переноса — старт не запускается»), но она РЕСУМЕБЕЛЬНА: упавший прогон
/// оставляет каталог projects/, следующий прогон доносит остаток (legacy-записи
/// в корне) и дописывает метаданные/кэш.
///
/// Worktree'ы переезят вместе с каталогами; git-метаданные чинятся
/// `git worktree repair` по настроенным репозиториям (best-effort: сбой —
/// предупреждение в лог, ветки и файлы целы). В устоявшемся layout прогон
/// дёшев: двигать нечего — repair не запускается.
/// </summary>
public static class ProjectStateMigration
{
    public const string DefaultProjectId = "default";

    public static void Migrate(string dataDir, string? reposFile = null, Action<string>? log = null)
    {
        var fullData = Path.GetFullPath(dataDir);
        var legacy = LegacyEntries(fullData);

        if (legacy.Count == 0 && File.Exists(Path.Combine(fullData, "projects.json")))
        {
            return; // уже проектный layout, в корне ничего не осталось
        }

        if (legacy.Count > 0)
        {
            MoveLegacy(fullData, legacy, reposFile, log);
        }
        else
        {
            EnsureFreshDefaultProject(fullData);
        }

        EnsureCache(fullData);
    }

    /// <summary>Записи в корне data/, кроме projects/ и projects.json.</summary>
    private static List<string> LegacyEntries(string fullData)
    {
        if (!Directory.Exists(fullData))
        {
            return [];
        }

        var result = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(fullData))
        {
            var name = Path.GetFileName(entry);
            if (name.Equals("projects", StringComparison.OrdinalIgnoreCase)
                || name.Equals("projects.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(entry);
        }

        return result;
    }

    private static void MoveLegacy(string fullData, List<string> legacy, string? reposFile, Action<string>? log)
    {
        var defaultDir = Path.Combine(fullData, "projects", DefaultProjectId);
        Directory.CreateDirectory(defaultDir);

        foreach (var entry in legacy)
        {
            if (Path.GetFileName(entry).Equals("workspaces", StringComparison.OrdinalIgnoreCase))
            {
                continue; // worktree'ы — отдельно (свой перенос + repair)
            }

            MoveEntry(entry, Path.Combine(defaultDir, Path.GetFileName(entry)));
        }

        var workspacesDir = Path.Combine(fullData, "workspaces");
        if (Directory.Exists(workspacesDir))
        {
            // Id проектов (имена каталогов projects/) — в здоровом проектном
            // layout workspaces/<projectId> это каталог НОВОГО layout, а не
            // legacy-каталог задачи: повторный прогон на здоровом
            // мультипроектном layout не должен схлопывать его в default/.
            MoveWorktreesToDefault(workspacesDir, ProjectIds(fullData), reposFile, log);
        }

        // Метаданные дефолтного проекта (нет при первом переносе и при возврате
        // после сбоя; синтез из каталога дал бы Paused — неверно для единственного).
        if (!File.Exists(Path.Combine(defaultDir, "project.json")))
        {
            new JsonFileStore(fullData).Write(
                Path.Combine("projects", DefaultProjectId, "project.json"), NewDefaultProject());
        }
    }

    private static void MoveWorktreesToDefault(
        string workspacesDir,
        HashSet<string> projectIds,
        string? reposFile,
        Action<string>? log)
    {
        var defaultDir = Path.Combine(workspacesDir, DefaultProjectId);
        Directory.CreateDirectory(defaultDir);

        var moved = 0;
        foreach (var child in Directory.EnumerateFileSystemEntries(workspacesDir))
        {
            var name = Path.GetFileName(child);
            if (name.Equals(DefaultProjectId, StringComparison.OrdinalIgnoreCase)
                || projectIds.Contains(name))
            {
                // Уже на месте (возврат после сбоя / устоявшийся layout) либо
                // каталог проекта НОВОГО layout (workspaces/<projectId>) —
                // не трогаем: схлопывание чужого проекта в default/ ломает
                // его worktree'ы (git-метаданные привязаны к путям).
                continue;
            }

            MoveEntry(child, Path.Combine(defaultDir, name));
            moved++;
        }

        if (moved > 0)
        {
            RepairWorktrees(defaultDir, reposFile, log);
        }
    }

    /// <summary>Id проектов — имена каталогов data/projects/ (пусто, если каталога нет).</summary>
    private static HashSet<string> ProjectIds(string fullData)
    {
        var projectsDir = Path.Combine(fullData, "projects");
        if (!Directory.Exists(projectsDir))
        {
            return [];
        }

        return new HashSet<string>(
            Directory.EnumerateDirectories(projectsDir).Select(dir => Path.GetFileName(dir)!),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Чистая установка (нет legacy, нет проектов): создать default.</summary>
    private static void EnsureFreshDefaultProject(string fullData)
    {
        var store = new JsonProjectStore(new JsonFileStore(fullData));
        if (store.LoadAll().Count == 0)
        {
            store.Save(NewDefaultProject());
        }
    }

    private static void EnsureCache(string fullData)
    {
        if (File.Exists(Path.Combine(fullData, "projects.json")))
        {
            return;
        }

        var store = new JsonProjectStore(new JsonFileStore(fullData));
        if (store.LoadAll().Count > 0)
        {
            store.RebuildCache();
        }
    }

    private static Project NewDefaultProject() => new()
    {
        Id = DefaultProjectId,
        Name = DefaultProjectId,
        NameSource = ProjectNameSource.User, // авто-именование не трогает (план)
        Status = ProjectStatus.Active,
        CreatedAt = DateTimeOffset.UtcNow,
        LastActiveAt = DateTimeOffset.UtcNow,
    };

    private static void MoveEntry(string source, string target)
    {
        if (Directory.Exists(source))
        {
            try
            {
                Directory.Move(source, target);
                return;
            }
            catch (IOException)
            {
                // Разные тома: копируем и удаляем источник.
                CopyTree(source, target);
                Directory.Delete(source, true);
                return;
            }
        }

        File.Move(source, target, overwrite: true);
    }

    private static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    /// <summary>
    /// Починить git-метаданные переехавших worktree'ов: `git worktree repair`
    /// по каждому репозиторию repos.json (свои worktree'ы определяются по
    /// gitfile'у — «gitdir: …»). Best-effort: сбой — предупреждение.
    /// </summary>
    private static void RepairWorktrees(string workspacesDefaultDir, string? reposFile, Action<string>? log)
    {
        var leaves = EnumerateWorktreeLeaves(workspacesDefaultDir);
        if (leaves.Count == 0)
        {
            return;
        }

        if (reposFile is null)
        {
            log?.Invoke(
                $"worktree repair пропущен: repos.json не задан ({leaves.Count} worktree'ов на новом месте)");
            return;
        }

        var repos = RepoConfigLoader.Load(reposFile);
        if (repos.Count == 0)
        {
            return; // репозитории не настроены — чинить не по чему
        }

        var git = new GitService();
        foreach (var repo in repos)
        {
            var repoGitDir = ResolveRepoGitDir(repo.Path);
            if (repoGitDir is null)
            {
                continue; // не директория репозитория (bare/отсутствует) — пропускаем
            }

            var owned = leaves.Where(leaf => IsWorktreeOf(leaf, repoGitDir)).ToList();
            if (owned.Count == 0)
            {
                continue;
            }

            GitResult result;
            try
            {
                // Синхронно осознанно: миграция выполняется на старте хоста
                // (до построения приложения, без sync context — дедлока
                // нет), а Migrate — синхронный API.
                result = git.RunAsync(repo.Path, ["worktree", "repair", .. owned]).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                log?.Invoke($"git worktree repair ({repo.Name}): {ex.Message}");
                continue;
            }

            if (!result.Success)
            {
                log?.Invoke($"git worktree repair ({repo.Name}): {result.Combined.Trim()}");
            }
        }
    }

    /// <summary>Каталоги-worktree (linked worktree: .git — файл, не директория).</summary>
    private static List<string> EnumerateWorktreeLeaves(string root)
    {
        List<string> result = [];
        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            if (File.Exists(Path.Combine(dir, ".git")))
            {
                result.Add(dir);
            }
        }

        return result;
    }

    private static string? ResolveRepoGitDir(string repoPath)
    {
        var gitDir = Path.Combine(repoPath, ".git");
        return Directory.Exists(gitDir) ? Path.GetFullPath(gitDir) : null;
    }

    /// <summary>Принадлежит ли worktree (по gitfile'у) данному репозиторию.</summary>
    private static bool IsWorktreeOf(string leaf, string repoGitDir)
    {
        var gitFile = Path.Combine(leaf, ".git");
        if (!File.Exists(gitFile))
        {
            return false;
        }

        var text = File.ReadAllText(gitFile).Trim();
        const string prefix = "gitdir:";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var adminDir = Path.GetFullPath(text[prefix.Length..].Trim());
        var root = Path.GetFullPath(repoGitDir);
        return adminDir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
