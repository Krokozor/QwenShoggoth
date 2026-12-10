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
        _repos = repos.ToDictionary(repo => repo.Name, StringComparer.OrdinalIgnoreCase);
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
    /// Гарантировать worktree агента: ветка задачи (от HEAD) → ветка агента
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
            var created = await _git.RunAsync(repo.Path, ["branch", taskBranch], cancellationToken);
            if (!created.Success)
            {
                return created;
            }
        }

        if (!await _git.BranchExistsAsync(repo.Path, agentBranch, cancellationToken))
        {
            var created = await _git.RunAsync(
                repo.Path, ["branch", agentBranch, taskBranch], cancellationToken);
            if (!created.Success)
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
}