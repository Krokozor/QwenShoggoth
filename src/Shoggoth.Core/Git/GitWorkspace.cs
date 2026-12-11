namespace Shoggoth.Core.Git;

/// <summary>
/// Git-воркспейсы (DESIGN.md §9.1): worktree на агента, ветки задачи и агента.
///
/// Именование веток: task/<taskId> и agents/<taskId>/<agentId>. В диздоке было
/// task/<taskId>/<agentId> — git запрещает ref, который одновременно файл и
/// директорию (task/T-1 и task/T-1/agent1 не могут сосуществовать), поэтому
/// ветки агентов вынесены в префикс agents/.
///
/// Layout: <workspaceRoot>/<taskId>/<agentId> — worktree агента;
///         <workspaceRoot>/<taskId>/_task — worktree ветки задачи (для мерджа).
/// </summary>
public sealed class GitWorkspace
{
    private readonly IGitService _git;
    private readonly Dictionary<string, RepoConfig> _repos;
    private readonly object _gate = new();

    public string WorkspaceRoot { get; }

    /// <summary>Все настроенные репозитории (для UI/дашборда).</summary>
    public IReadOnlyCollection<RepoConfig> Repos
    {
        get { lock (_gate) return _repos.Values.ToList(); }
    }

    /// <summary>Добавить/заменить репозиторий (горячее обновление из UI).</summary>
    public void AddRepo(RepoConfig repo)
    {
        lock (_gate) _repos[repo.Name] = repo;
    }

    /// <summary>Удалить репозиторий из воркспейса (персист конфига — забота UI).</summary>
    public bool RemoveRepo(string name)
    {
        lock (_gate) return _repos.Remove(name);
    }

    public GitWorkspace(IGitService git, IEnumerable<RepoConfig> repos, string workspaceRoot)
    {
        _git = git;

        // W3-8: дубли имён репозиториев (без учёта регистра) в repos.json роняли
        // хост на старте (ToDictionary бросает ArgumentException). Оставляем
        // первое вхождение — дедупликация честнее краша.
        _repos = new Dictionary<string, RepoConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in repos)
        {
            _repos.TryAdd(repo.Name, repo);
        }

        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
    }

    /// <summary>Репозиторий по имени; если имя null/неизвестно — первый (дефолт).</summary>
    public RepoConfig? ResolveRepo(string? repoName)
    {
        lock (_gate)
        {
            return repoName is not null && _repos.TryGetValue(repoName, out var repo)
                ? repo
                : _repos.Values.OrderBy(r => r.Name, StringComparer.Ordinal).FirstOrDefault();
        }
    }

    public string GetWorktreePath(string taskId, string agentId) =>
        Path.Combine(WorkspaceRoot, taskId, agentId);

    public string GetTaskWorktreePath(string taskId) =>
        Path.Combine(WorkspaceRoot, taskId, "_task");

    public static string GetTaskBranch(string taskId) => $"task/{taskId}";

    public static string GetAgentBranch(string taskId, string agentId) =>
        $"agents/{taskId}/{agentId}";

    /// <summary>
    /// Гарантировать worktree агента: ветка задачи (от BaseBranch) → ветка агента
    /// (от ветки задачи) → worktree. Идемпотентно.
    /// </summary>
    public async Task<GitResult> EnsureWorktreeAsync(
        RepoConfig repo,
        string taskId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = GetWorktreePath(taskId, agentId);
        if (Directory.Exists(worktreePath))
        {
            // В linked worktree .git — файл (gitfile), не директория.
            var gitMarker = Path.Combine(worktreePath, ".git");
            return File.Exists(gitMarker) || Directory.Exists(gitMarker)
                ? new GitResult(true, 0, $"Worktree уже существует: {worktreePath}", "")
                : new GitResult(false, -1, "", $"Каталог занят (не worktree): {worktreePath}");
        }

        var taskBranch = GetTaskBranch(taskId);
        var agentBranch = GetAgentBranch(taskId, agentId);

        if (!await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken))
        {
            // D-4 (волна 4): ветка задачи форкается ОТ BaseBranch, а не от текущего
            // HEAD — иначе репозиторий, оставленный на feature-ветке, засоряет все
            // задачи чужими коммитами. Если BaseBranch нет локально — явный отказ
            // (конфиг репозитория нужно починить), а не тихий форк от HEAD.
            var created = await _git.RunAsync(
                repo.Path, ["branch", taskBranch, repo.BaseBranch], cancellationToken);

            // Гонка: конкурентное создание той же ветки (двух агентов назначили
            // на одну задачу) — «already exists» НЕ ошибка, ветка пригодна.
            // Перепроверка отделяет гонку от настоящего отказа (BaseBranch нет).
            if (!created.Success
                && !await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken))
            {
                return new GitResult(
                    false, created.ExitCode, created.Output,
                    $"Не удалось создать {taskBranch} от BaseBranch '{repo.BaseBranch}': " +
                    created.Error);
            }
        }

        if (!await _git.BranchExistsAsync(repo.Path, agentBranch, cancellationToken))
        {
            var created = await _git.RunAsync(
                repo.Path, ["branch", agentBranch, taskBranch], cancellationToken);

            // Та же гонка на ветке агента: перепроверка — уже существует или отказ.
            if (!created.Success
                && !await _git.BranchExistsAsync(repo.Path, agentBranch, cancellationToken))
            {
                return created;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
        return await _git.WorktreeAddAsync(repo.Path, worktreePath, agentBranch, cancellationToken);
    }

    /// <summary>
    /// Смержить ветку агента в ветку задачи (в worktree задачи). Конфликт →
    /// ненулевой exit и вывод с конфликтами (эскалация директору/человеку).
    /// </summary>
    public async Task<GitResult> MergeAgentIntoTaskAsync(
        RepoConfig repo,
        string taskId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var taskWorktree = GetTaskWorktreePath(taskId);
        var taskBranch = GetTaskBranch(taskId);
        var agentBranch = GetAgentBranch(taskId, agentId);

        if (!Directory.Exists(taskWorktree))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(taskWorktree)!);
            var added = await _git.WorktreeAddAsync(repo.Path, taskWorktree, taskBranch, cancellationToken);
            if (!added.Success)
            {
                return added;
            }
        }

        return await _git.MergeAsync(taskWorktree, agentBranch, cancellationToken);
    }

    /// <summary>Удалить worktree агента (ветки сохраняются — работа остаётся в git).</summary>
    public async Task<GitResult> RemoveWorktreeAsync(
        RepoConfig repo,
        string taskId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var worktreePath = GetWorktreePath(taskId, agentId);
        if (!Directory.Exists(worktreePath))
        {
            return new GitResult(true, 0, "Worktree не существует", "");
        }

        return await _git.WorktreeRemoveAsync(repo.Path, worktreePath, cancellationToken);
    }

    /// <summary>
    /// Уборка задачи после Done (D-5, аудит волны 4): _task-worktree и ветки
    /// task/&lt;id&gt; / agents/&lt;id&gt;/* больше не копятся вечно (диск + git worktree list).
    ///
    /// Ветки удаляются ТОЛЬКО безопасным <c>git branch -d</c>: неслитая работа
    /// остаётся в git и видна оператору. Ветки, занятые живыми worktree'ами,
    /// git тоже не отдаст — это нормально. Уборка best-effort: сбой не откатывает
    /// мердж (вызывающий фиксирует событие task.cleanup_failed).
    /// </summary>
    public async Task<GitResult> CleanupTaskAsync(
        RepoConfig repo,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var outputs = new List<string>();

        // 1. _task-worktree (создаётся при мердже агента в ветку задачи).
        var taskWorktree = GetTaskWorktreePath(taskId);
        if (Directory.Exists(taskWorktree))
        {
            var removed = await _git.WorktreeRemoveAsync(repo.Path, taskWorktree, cancellationToken);
            outputs.Add($"worktree _task: {removed.Combined}");
            if (!removed.Success)
            {
                return new GitResult(
                    false, removed.ExitCode, string.Join("\n", outputs), removed.Error);
            }

            // Опустевший каталог задачи убираем, если агентских worktree не осталось.
            TryRemoveEmptyDirectory(Path.GetDirectoryName(taskWorktree)!);
        }

        // 2. Ветка задачи: -d — только если слита в base (после успешного мерджа — да).
        var taskBranch = GetTaskBranch(taskId);
        if (await _git.BranchExistsAsync(repo.Path, taskBranch, cancellationToken))
        {
            var deleted = await _git.RunAsync(
                repo.Path, ["branch", "-d", taskBranch], cancellationToken);
            outputs.Add($"branch {taskBranch}: {deleted.Combined}");
            // Отказ -d (ветка не слита / занята worktree) — не ошибка уборки:
            // работа остаётся в git, решение об удалении — за оператором.
        }

        // 3. Ветки агентов задачи: agents/<taskId>/*.
        var list = await _git.RunAsync(
            repo.Path, ["branch", "--list", $"agents/{taskId}/*"], cancellationToken);
        if (list.Success)
        {
            foreach (var line in list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.Trim().TrimStart('*', ' ');
                if (name.Length == 0)
                {
                    continue;
                }

                var deleted = await _git.RunAsync(
                    repo.Path, ["branch", "-d", name], cancellationToken);
                outputs.Add($"branch {name}: {deleted.Combined}");
            }
        }

        return new GitResult(true, 0, string.Join("\n", outputs), "");
    }

    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (IOException)
        {
            // уборка best-effort
        }
    }
}