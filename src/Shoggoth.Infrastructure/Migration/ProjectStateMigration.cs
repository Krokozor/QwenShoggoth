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
///
/// Перенос никогда не перезаписывает (R01): если назначение уже существует,
/// каталоги сливаются только без байтовых конфликтов, иначе сохраняются обе
/// копии и выдаётся предупреждение; межтомовый перенос идёт через временный
/// каталог со сверкой. Любой сбой оставляет источник нетронутым.
///
/// Как legacy распознаются только известные элементы прежнего формата
/// (board/, agents/, background/, pinned-files.json, workspaces/); каталоги
/// хоста в корне data (browser-profile, diagnostics, previews…) не трогаются
/// и попадают в отчёт о пропущенных (R02). Голый workspaces/ не триггерит
/// миграцию, когда проектный layout уже есть (R03).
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

        // Голый workspaces/ не триггер миграции, когда проектный layout уже
        // есть: в новом layout workspaces/<projectId> — каталоги проектов, а
        // не legacy-каталоги задач (R03: удаление default не должно его
        // воскрешать).
        var workspacesOnly = legacy.Count == 1
            && Path.GetFileName(legacy[0]).Equals("workspaces", StringComparison.OrdinalIgnoreCase);
        var hasProjectLayout = Directory.Exists(Path.Combine(fullData, "projects"))
            || File.Exists(Path.Combine(fullData, "projects.json"));

        // R03 + здоровый layout: переносить нечего — и отчёт о пропущенных
        // печатать нечем. Иначе КАЖДЫЙ старт хоста спамит варнингами на все
        // хостовые записи корня data (browser-profile, notifications.json, …),
        // хотя миграция не делает ничего. Выходим ДО отчёта.
        if (workspacesOnly && hasProjectLayout)
        {
            EnsureFreshDefaultProject(fullData);
            EnsureCache(fullData);
            return;
        }

        ReportSkippedEntries(fullData, log);

        // Без layout workspaces/<task> — прежний формат, переносим.
        if (legacy.Count > 0 && (!workspacesOnly || !hasProjectLayout))
        {
            MoveLegacy(fullData, legacy, reposFile, log);
        }
        else
        {
            EnsureFreshDefaultProject(fullData);
        }

        EnsureCache(fullData);
    }

    /// <summary>
    /// Известные элементы прежнего формата (до проектного layout): имя →
    /// ожидаемый тип (IsDirectory). Всё остальное в корне data — каталоги
    /// хоста (browser-profile, diagnostics, previews…) или данные
    /// пользователя — кандидатами на перенос НЕ является (R02: раньше
    /// кандидатом было всё, кроме projects/ и projects.json, и любая новая
    /// папка хоста уезжала в projects/default).
    /// </summary>
    private static readonly (string Name, bool IsDirectory)[] KnownLegacy =
    [
        ("board", true),
        ("agents", true),
        ("background", true),
        ("workspaces", true),
        ("pinned-files.json", false),
    ];

    /// <summary>Записи в корне data/, распознанные как элементы прежнего формата.</summary>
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

            var known = KnownLegacy.FirstOrDefault(k =>
                k.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (known.Name is null)
            {
                continue; // не элемент прежнего формата — не трогаем (R02)
            }

            // Имя совпало, но тип не тот (файл вместо каталога и т.п.) — это
            // не legacy-элемент; попадёт в отчёт пропущенных.
            if (Directory.Exists(entry) == known.IsDirectory)
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>
    /// Отчёт о записях корня data, которые не являются элементами прежнего
    /// формата и потому не переносятся (R02: владелец видит, что осталось на
    /// месте и почему).
    /// </summary>
    private static void ReportSkippedEntries(string fullData, Action<string>? log)
    {
        if (log is null || !Directory.Exists(fullData))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(fullData))
        {
            var name = Path.GetFileName(entry);
            if (name.Equals("projects", StringComparison.OrdinalIgnoreCase)
                || name.Equals("projects.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Известный элемент прежнего формата (имя И тип) обработает миграция
            // либо он осознанно остаётся (R03); имя совпало, но тип не тот —
            // перенос не состоится, как у незнакомых имён: в отчёт пропущенных.
            var known = KnownLegacy.FirstOrDefault(
                k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (known.Name is not null && Directory.Exists(entry) == known.IsDirectory)
            {
                continue;
            }

            log($"миграция: «{name}» не похож на элемент прежнего формата — оставлен на месте, не переносится");
        }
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

            MoveEntry(entry, Path.Combine(defaultDir, Path.GetFileName(entry)), log);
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

            MoveEntry(child, Path.Combine(defaultDir, name), log);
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

    /// <summary>
    /// Переносит запись НЕ перезаписывая ничего (R01: потеря данных при
    /// конфликте). Назначение занято — каталоги сливаем только без байтовых
    /// конфликтов (иначе обе копии сохраняются и предупреждаем), файл с
    /// тем же содержимым — источник избыточен, с другим — конфликт. Межтомовый
    /// перенос — через временный каталог со сверкой: источник удаляем лишь
    /// после байт-в-байт копии в назначении. Любой сбой оставляет источник.
    /// </summary>
    private static void MoveEntry(string source, string target, Action<string>? log)
    {
        if (Directory.Exists(source))
        {
            MoveDirectory(source, target, log);
            return;
        }

        if (File.Exists(target))
        {
            if (SameBytes(source, target))
            {
                File.Delete(source); // Идентичная копия: источник избыточен.
            }
            else
            {
                log?.Invoke(
                    $"миграция: конфликт {source} и {target} — байты различаются, " +
                    "обе копии сохранены");
            }

            return;
        }

        File.Move(source, target);
    }

    private static void MoveDirectory(string source, string target, Action<string>? log)
    {
        if (Directory.Exists(target))
        {
            MergeTreeIntoExisting(source, target, log);
            return;
        }

        try
        {
            Directory.Move(source, target);
            return;
        }
        catch (IOException)
        {
            // Перенос не состоялся (источник цел, назначение пусто) — например,
            // разные тома. Иначе — пробрасываем: старт не запускается,
            // миграция возобновится в следующий раз.
            if (!Directory.Exists(source) || Directory.Exists(target))
            {
                throw;
            }
        }

        CopyTreeVerified(source, target);
    }

    /// <summary>
    /// Слияние дерева с уже существующим каталогом назначения. Сначала план:
    /// поиск конфликтов (тот же относительный путь — другие байты). При любом
    /// конфликте не трогаем ничего и предупреждаем (обе копии сохраняются —
    /// владелец разрешает вручную). Иначе копируем отсутствующие файлы,
    /// сверяем результат и только потом удаляем источник.
    /// </summary>
    private static void MergeTreeIntoExisting(string source, string target, Action<string>? log)
    {
        var conflicts = new List<string>();
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var counterpart = Path.Combine(target, relative);
            if (File.Exists(counterpart) && !SameBytes(file, counterpart))
            {
                conflicts.Add(relative);
            }
        }

        if (conflicts.Count > 0)
        {
            var preview = string.Join(", ", conflicts.Take(5));
            if (conflicts.Count > 5)
            {
                preview += ", …";
            }

            log?.Invoke(
                $"миграция: конфликт между {source} и {target} " +
                $"({conflicts.Count} файл(ов): {preview}). " +
                "Импорт остановлен — обе копии сохранены, разрешите вручную.");
            return;
        }

        CopyMissing(source, target);
        VerifyTree(source, target);
        Directory.Delete(source, true);
    }

    /// <summary>Копирует отсутствующие в назначении файлы; существующие не трогает.</summary>
    private static void CopyMissing(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));
            if (!File.Exists(destination))
            {
                File.Copy(file, destination);
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyMissing(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    /// <summary>Сверяет, что каждый файл источника имеет байт-идентичную пару в назначении.</summary>
    private static void VerifyTree(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var counterpart = Path.Combine(target, relative);
            if (!File.Exists(counterpart) || !SameBytes(file, counterpart))
            {
                throw new IOException($"сверка копии не удалась: {relative} ({source} → {target})");
            }
        }
    }

    /// <summary>
    /// Межтомовое копирование: во временный каталог рядом с назначением,
    /// сверка, перенос в назначение — и только потом удаление источника.
    /// При любом сбое источник цел; остаточный временный каталог убирается
    /// при следующем прогоне.
    /// </summary>
    private static void CopyTreeVerified(string source, string target)
    {
        var temp = target + ".migration-tmp";
        if (Directory.Exists(temp))
        {
            Directory.Delete(temp, true); // Остаток прошлого сбоя; источник цел.
        }

        try
        {
            CopyTree(source, temp);
            VerifyTree(source, temp);
            Directory.Move(temp, target);
        }
        catch
        {
            TryDeleteDirectory(temp);
            throw;
        }

        Directory.Delete(source, true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Остаточный временный каталог ничего не блокирует: уберётся в следующий раз.
        }
    }

    /// <summary>Побайтовое сравнение файлов (длина + посимвольно по блокам).</summary>
    private static bool SameBytes(string a, string b)
    {
        var length = new FileInfo(a).Length;
        if (length != new FileInfo(b).Length)
        {
            return false;
        }

        if (length == 0)
        {
            return true;
        }

        const int chunkSize = 81_920;
        var bufferA = new byte[chunkSize];
        var bufferB = new byte[chunkSize];
        using var streamA = File.OpenRead(a);
        using var streamB = File.OpenRead(b);
        while (true)
        {
            var readA = ReadChunk(streamA, bufferA);
            var readB = ReadChunk(streamB, bufferB);
            if (readA != readB)
            {
                return false;
            }

            if (readA == 0)
            {
                return true;
            }

            for (var i = 0; i < readA; i++)
            {
                if (bufferA[i] != bufferB[i])
                {
                    return false;
                }
            }
        }
    }

    private static int ReadChunk(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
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
