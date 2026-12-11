using Shoggoth.Core.Git;
using Shoggoth.Core.Projects;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Migration;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// ProjectStateMigration (PROJECTS.md, волна 1): перенос legacy-layout в
/// data/projects/default/, worktree'и в data/workspaces/default/ + repair
/// git-метаданных, возобновляемость после сбоя, идемпотентность.
/// </summary>
public class ProjectMigrationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_migration_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string _dataDir;

    public ProjectMigrationTests()
    {
        _dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try
        {
            // Git loose objects на Windows read-only: Directory.Delete без
            // снятия атрибута падает с UnauthorizedAccessException.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, true);
        }
        catch (Exception)
        {
            // Уборка фикстуры — не критична (паттерн GitServiceTests).
        }
    }

    private JsonProjectStore Store() => new(new JsonFileStore(_dataDir));

    private static GitResult Run(GitService git, string workDir, string[] args) =>
        git.RunAsync(workDir, args).GetAwaiter().GetResult();

    [Fact]
    public void Migrate_LegacyLayout_MovesToDefaultProject()
    {
        Directory.CreateDirectory(Path.Combine(_dataDir, "board"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "events.jsonl"), "{}\n");
        File.WriteAllText(Path.Combine(_dataDir, "board", "tasks.json"), "[]");
        Directory.CreateDirectory(Path.Combine(_dataDir, "agents", "xyz12345"));
        File.WriteAllText(Path.Combine(_dataDir, "agents", "xyz12345", "state.json"), "{}");
        File.WriteAllText(Path.Combine(_dataDir, "pinned-files.json"), "[]");

        ProjectStateMigration.Migrate(_dataDir);

        Assert.True(File.Exists(Path.Combine(_dataDir, "projects", "default", "board", "events.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "projects", "default", "agents", "xyz12345", "state.json")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "projects", "default", "pinned-files.json")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "board")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "agents")));

        var project = Assert.Single(Store().LoadAll());
        Assert.Equal("default", project.Id);
        Assert.Equal(ProjectNameSource.User, project.NameSource);
        Assert.Equal(ProjectStatus.Active, project.Status);
    }

    [Fact]
    public void Migrate_EmptyDataDir_CreatesDefaultProject()
    {
        ProjectStateMigration.Migrate(_dataDir);

        var project = Assert.Single(Store().LoadAll());
        Assert.Equal("default", project.Id);
        Assert.Equal(ProjectStatus.Active, project.Status);
        Assert.True(File.Exists(Path.Combine(_dataDir, "projects", "default", "project.json")));
    }

    [Fact]
    public void Migrate_DataDirMissing_CreatesDefaultProject()
    {
        var missing = Path.Combine(_root, "missing-data");

        ProjectStateMigration.Migrate(missing);

        var project = Assert.Single(new JsonProjectStore(new JsonFileStore(missing)).LoadAll());
        Assert.Equal("default", project.Id);
    }

    [Fact]
    public void Migrate_AlreadyProjectLayout_NoOp()
    {
        Store().Save(new Project { Id = "custom111", Name = "Свой", NameSource = ProjectNameSource.User });

        ProjectStateMigration.Migrate(_dataDir);

        var project = Assert.Single(Store().LoadAll());
        Assert.Equal("custom111", project.Id);
    }

    [Fact]
    public void Migrate_Idempotent_SecondRunNoOp()
    {
        Directory.CreateDirectory(Path.Combine(_dataDir, "board"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "events.jsonl"), "{}\n");

        ProjectStateMigration.Migrate(_dataDir);
        ProjectStateMigration.Migrate(_dataDir);

        var project = Assert.Single(Store().LoadAll());
        Assert.Equal("default", project.Id);
        Assert.True(File.Exists(Path.Combine(_dataDir, "projects", "default", "board", "events.jsonl")));
    }

    [Fact]
    public void Migrate_PartialRun_Resumes()
    {
        // Возврат после сбоя: projects/default уже создан с бордом,
        // в корне остался agents/.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default", "board"));
        File.WriteAllText(Path.Combine(_dataDir, "projects", "default", "board", "events.jsonl"), "{}\n");
        Directory.CreateDirectory(Path.Combine(_dataDir, "agents", "xyz12345"));
        File.WriteAllText(Path.Combine(_dataDir, "agents", "xyz12345", "state.json"), "{}");

        ProjectStateMigration.Migrate(_dataDir);

        Assert.True(
            File.Exists(Path.Combine(_dataDir, "projects", "default", "agents", "xyz12345", "state.json")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "agents")));

        var project = Assert.Single(Store().LoadAll());
        Assert.Equal("default", project.Id);
        Assert.Equal(ProjectStatus.Active, project.Status);
    }

    [Fact]
    public void Migrate_LostCache_RebuildsFromDirectories()
    {
        Store().Save(new Project { Id = "custom111", Name = "Свой", NameSource = ProjectNameSource.User });
        File.Delete(Path.Combine(_dataDir, "projects.json"));

        ProjectStateMigration.Migrate(_dataDir);

        var project = Assert.Single(Store().LoadAll());
        Assert.Equal("custom111", project.Id);
        Assert.True(File.Exists(Path.Combine(_dataDir, "projects.json")));
    }

    [Fact]
    public void Migrate_Workspaces_MovedAndRepaired()
    {
        // Настоящий репозиторий + worktree на legacy-пути.
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        var git = new GitService();
        Run(git, repo, ["init", "-b", "main"]);
        Run(git, repo, ["config", "user.email", "test@shoggoth"]);
        Run(git, repo, ["config", "user.name", "Shoggoth Test"]);
        File.WriteAllText(Path.Combine(repo, "README.md"), "# test");
        Run(git, repo, ["add", "."]);
        Run(git, repo, ["commit", "-m", "init"]);
        Run(git, repo, ["branch", "task/T-1"]);

        var oldWorktree = Path.Combine(_dataDir, "workspaces", "T-1", "agent11111");
        Directory.CreateDirectory(Path.GetDirectoryName(oldWorktree)!);
        var added = Run(git, repo, ["worktree", "add", oldWorktree, "task/T-1"]);
        Assert.True(added.Success, added.Combined);

        Directory.CreateDirectory(Path.Combine(_dataDir, "board"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "events.jsonl"), "{}\n");

        var reposFile = Path.Combine(_root, "repos.json");
        File.WriteAllText(
            reposFile,
            $$"""[{"name": "main", "path": "{{repo.Replace("\\", "/")}}", "baseBranch": "main"}]""");

        ProjectStateMigration.Migrate(_dataDir, reposFile);

        var newWorktree = Path.Combine(_dataDir, "workspaces", "default", "T-1", "agent11111");
        Assert.True(Directory.Exists(newWorktree));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "workspaces", "T-1")));

        // Git-метаданные починены: worktree живёт на новом пути.
        var status = Run(git, newWorktree, ["status", "--porcelain"]);
        Assert.True(status.Success, status.Combined);

        var list = Run(git, repo, ["worktree", "list", "--porcelain"]);
        Assert.True(list.Success, list.Combined);
        Assert.Contains(
            newWorktree.Replace("\\", "/"),
            list.Output.Replace("\\", "/"));
    }

    [Fact]
    public void Migrate_HealthyMultiProjectLayout_WorkspacesNotSwallowed()
    {
        // Аудит: здоровый layout после миграции + второй проект с worktree'ами:
        // projects/{default,p2} + projects.json + workspaces/{default,p2}.
        // workspaces/<projectId> — каталог НОВОГО layout, а не legacy-каталог
        // задачи: повторный прогон (Migration вызывается на КАЖДОМ старте хоста)
        // не должен схлопывать его в default/ — иначе git-метаданные worktree'ов
        // p2 указывают на исчезнувший путь и проект ломается.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default", "board"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "p2", "board"));
        File.WriteAllText(Path.Combine(_dataDir, "projects.json"), "[]");
        Directory.CreateDirectory(Path.Combine(_dataDir, "workspaces", "default", "T-1", "agent11111"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "workspaces", "p2", "T-2", "agent22222"));

        ProjectStateMigration.Migrate(_dataDir);

        Assert.True(Directory.Exists(Path.Combine(_dataDir, "workspaces", "p2", "T-2", "agent22222")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "workspaces", "default", "p2")));
    }

    [Fact]
    public void Migrate_LostCacheMultiProject_WorkspacesNotSwallowed()
    {
        // Тот же сценарий, но projects.json потерян (Migrate_LostCache_*):
        // каталоги projects/{p1,p2} — источник истины, workspaces/{p1,p2} —
        // их каталоги НОВОГО layout. Кэш перестраивается, worktree'ы целы.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "p1", "board"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "p2", "board"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "workspaces", "p1", "T-1", "agent11111"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "workspaces", "p2", "T-2", "agent22222"));

        ProjectStateMigration.Migrate(_dataDir);

        Assert.True(Directory.Exists(Path.Combine(_dataDir, "workspaces", "p1", "T-1", "agent11111")));
        Assert.True(Directory.Exists(Path.Combine(_dataDir, "workspaces", "p2", "T-2", "agent22222")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "projects.json"))); // кэш перестроен
    }

    [Fact]
    public void Migrate_WorkspacesWithoutRepos_MovedButNoRepair()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        var git = new GitService();
        Run(git, repo, ["init", "-b", "main"]);
        Run(git, repo, ["config", "user.email", "test@shoggoth"]);
        Run(git, repo, ["config", "user.name", "Shoggoth Test"]);
        File.WriteAllText(Path.Combine(repo, "README.md"), "# test");
        Run(git, repo, ["add", "."]);
        Run(git, repo, ["commit", "-m", "init"]);
        Run(git, repo, ["branch", "task/T-1"]);

        var oldWorktree = Path.Combine(_dataDir, "workspaces", "T-1", "agent11111");
        Directory.CreateDirectory(Path.GetDirectoryName(oldWorktree)!);
        Run(git, repo, ["worktree", "add", oldWorktree, "task/T-1"]);

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);

        // Каталоги переехали, repair пропущен (repos.json не задан) — предупреждение.
        Assert.True(Directory.Exists(Path.Combine(_dataDir, "workspaces", "default", "T-1", "agent11111")));
        Assert.Contains(warnings, w => w.Contains("repair"));
    }
}
