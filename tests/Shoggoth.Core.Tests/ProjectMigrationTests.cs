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

    // ---- R01 (внешнее ревью 2026-12-12): миграция не уничтожает данные ----

    [Fact]
    public void Migrate_ConflictingBoard_KeepsBothVersions()
    {
        // Сценарий стенда: актуальная доска в projects/default/board, старая
        // копия в корне data/board. Миграция не имеет права затереть актуальную
        // старым и удалить старую; конфликт виден владельцу до первой записи.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default", "board"));
        File.WriteAllText(
            Path.Combine(_dataDir, "projects", "default", "board", "tasks.json"),
            """{"Tasks":[{"Id":"T-1","Title":"CURRENT"}]}""");
        Directory.CreateDirectory(Path.Combine(_dataDir, "board"));
        File.WriteAllText(
            Path.Combine(_dataDir, "board", "tasks.json"),
            """{"Tasks":[{"Id":"T-1","Title":"STALE"}]}""");

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add); // Второй рестарт: по-прежнему без затирания.

        Assert.Contains(
            "CURRENT",
            File.ReadAllText(Path.Combine(_dataDir, "projects", "default", "board", "tasks.json")));
        Assert.Contains(
            "STALE",
            File.ReadAllText(Path.Combine(_dataDir, "board", "tasks.json")));
        Assert.Contains(warnings, w => w.Contains("конфликт"));
    }

    [Fact]
    public void Migrate_ConflictingSingleFile_KeepsBothVersions()
    {
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default"));
        File.WriteAllText(Path.Combine(_dataDir, "projects", "default", "pinned-files.json"), "[1]");
        File.WriteAllText(Path.Combine(_dataDir, "pinned-files.json"), "[2]");

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);

        Assert.Equal(
            "[1]",
            File.ReadAllText(Path.Combine(_dataDir, "projects", "default", "pinned-files.json")));
        Assert.Equal("[2]", File.ReadAllText(Path.Combine(_dataDir, "pinned-files.json")));
        Assert.Contains(warnings, w => w.Contains("конфликт"));
    }

    [Fact]
    public void Migrate_IdenticalDuplicate_SourceRemovedTargetKept()
    {
        // Байт-в-байт совпадающая копия: источник избыточен, цели ничего не должно.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default", "board"));
        File.WriteAllText(Path.Combine(_dataDir, "projects", "default", "board", "tasks.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_dataDir, "board"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "tasks.json"), "{}");

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);

        Assert.True(File.Exists(
            Path.Combine(_dataDir, "projects", "default", "board", "tasks.json")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "board")));
        Assert.DoesNotContain(warnings, w => w.Contains("конфликт"));
    }

    [Fact]
    public void Migrate_ComplementaryTrees_MergedWithoutLoss()
    {
        // Возврат после частичного переноса: в назначении половина файлов,
        // в источнике другая половина — слияние без потерь, источник убирается.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default", "board"));
        File.WriteAllText(
            Path.Combine(_dataDir, "projects", "default", "board", "tasks.json"), "T");
        Directory.CreateDirectory(Path.Combine(_dataDir, "board", "nested"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "events.jsonl"), "E");
        File.WriteAllText(Path.Combine(_dataDir, "board", "nested", "x.txt"), "X");

        ProjectStateMigration.Migrate(_dataDir);

        Assert.True(File.Exists(
            Path.Combine(_dataDir, "projects", "default", "board", "tasks.json")));
        Assert.True(File.Exists(
            Path.Combine(_dataDir, "projects", "default", "board", "events.jsonl")));
        Assert.True(File.Exists(
            Path.Combine(_dataDir, "projects", "default", "board", "nested", "x.txt")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "board")));
    }

    [Fact]
    public void Migrate_FailedMove_SourcePreserved()
    {
        // Назначение занято файлом вместо каталога: перенос завершается ошибкой.
        // Источник должен остаться целым (миграция возобновима), временный
        // каталог сверки — не остаться.
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "default"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "board", "nested"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "nested", "f.txt"), "x");
        File.WriteAllText(Path.Combine(_dataDir, "projects", "default", "board"), "occupied");

        var exception = Record.Exception(() => ProjectStateMigration.Migrate(_dataDir));

        Assert.NotNull(exception);
        Assert.True(File.Exists(Path.Combine(_dataDir, "board", "nested", "f.txt")));
        Assert.Equal(
            "occupied",
            File.ReadAllText(Path.Combine(_dataDir, "projects", "default", "board")));
        Assert.False(Directory.Exists(
            Path.Combine(_dataDir, "projects", "default", "board.migration-tmp")));
    }

    // ---- R02 (внешнее ревью): каталоги хоста не уезжают в projects/default ----

    [Fact]
    public void Migrate_HostDirectories_NotMovedIntoProject()
    {
        // Стенд: после миграции хост создаёт browser-profile/diagnostics/custom
        // в корне data. Повторный прогон миграции (КАЖДЫЙ старт) не имеет права
        // относить их к legacy-формату и тащить в projects/default.
        Store().Save(new Project { Id = "default", Name = "default", NameSource = ProjectNameSource.User });
        Directory.CreateDirectory(Path.Combine(_dataDir, "browser-profile"));
        File.WriteAllText(Path.Combine(_dataDir, "browser-profile", "fixture"), "{}");
        Directory.CreateDirectory(Path.Combine(_dataDir, "diagnostics"));
        File.WriteAllText(Path.Combine(_dataDir, "diagnostics", "fixture"), "{}");
        Directory.CreateDirectory(Path.Combine(_dataDir, "custom"));
        File.WriteAllText(Path.Combine(_dataDir, "custom", "fixture"), "{}");

        ProjectStateMigration.Migrate(_dataDir);

        Assert.True(File.Exists(Path.Combine(_dataDir, "browser-profile", "fixture")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "diagnostics", "fixture")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "custom", "fixture")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "projects", "default", "browser-profile")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "projects", "default", "diagnostics")));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "projects", "default", "custom")));
    }

    [Fact]
    public void Migrate_UnknownEntries_ReportedAndKept()
    {
        // Редкий неизвестный элемент не переносится молча: остаётся на месте,
        // владелец получает отчёт (R02: «отчёт о пропущенных элементах»).
        Directory.CreateDirectory(Path.Combine(_dataDir, "board"));
        File.WriteAllText(Path.Combine(_dataDir, "board", "tasks.json"), "[]");
        File.WriteAllText(Path.Combine(_dataDir, "mystery.txt"), "??");

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);

        Assert.True(File.Exists(Path.Combine(_dataDir, "projects", "default", "board", "tasks.json")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "mystery.txt")));
        Assert.Contains(warnings, w => w.Contains("mystery.txt"));
    }

    [Fact]
    public void Migrate_KnownNameWrongType_ReportedAndKept()
    {
        // Имя из KnownLegacy, но тип не тот (файл вместо каталога): LegacyEntries
        // такой элемент не переносит — и он попадает в отчёт пропущенных
        // (R02: владелец видит, что осталось на месте и почему), а не молчит.
        File.WriteAllText(Path.Combine(_dataDir, "board"), "не каталог");

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);

        Assert.True(File.Exists(Path.Combine(_dataDir, "board")));
        Assert.Contains(warnings, w => w.Contains("board"));
    }

    // ---- R03 (внешнее ревью): удалённый default не воскрешается ----

    [Fact]
    public void Migrate_DeletedDefault_NotResurrected()
    {
        // Стенд: второй проект создан, default удалён через API, в workspaces
        // осталась рабочая копия второго проекта. Рестарты не должны заново
        // создавать default и выбирать его активным.
        Store().Save(new Project { Id = "keep123", Name = "Keep", NameSource = ProjectNameSource.User });
        Directory.CreateDirectory(Path.Combine(_dataDir, "workspaces", "keep123", "T-1"));
        File.WriteAllText(Path.Combine(_dataDir, "workspaces", "keep123", "T-1", "marker"), "kept");

        ProjectStateMigration.Migrate(_dataDir);
        ProjectStateMigration.Migrate(_dataDir);

        var projects = Store().LoadAll();
        Assert.Equal("keep123", Assert.Single(projects).Id);
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "projects", "default")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "workspaces", "keep123", "T-1", "marker")));
    }

    [Fact]
    public void Migrate_BareWorkspacesHealthyLayout_NoSkipReportSpam()
    {
        // Репро лавины: workspaces/<projectId> — каталог НОВОГО layout (не legacy-
        // каталог задачи), проектный layout здоров. Переносить нечего → отчёт о
        // пропущенных НЕ печатается: иначе КАЖДЫЙ старт хоста спамил бы варнингами
        // на хостовые записи корня data (browser-profile, …), хотя миграция ничего
        // не делает. Варнинги до фикса сыпались на каждый старте.
        Store().Save(new Project { Id = "p1", Name = "P1", NameSource = ProjectNameSource.User });
        Directory.CreateDirectory(Path.Combine(_dataDir, "projects", "p1")); // гарантирует projects/ (hasProjectLayout)
        Directory.CreateDirectory(Path.Combine(_dataDir, "workspaces", "p1", "T-1", "agent11111"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "browser-profile")); // хостовая запись корня data

        var warnings = new List<string>();
        ProjectStateMigration.Migrate(_dataDir, null, warnings.Add);

        Assert.Empty(warnings); // отчёт о пропущенных не печатается (лавина убрана)
        Assert.True(Directory.Exists(Path.Combine(_dataDir, "workspaces", "p1", "T-1", "agent11111"))); // ворктри цел
        Assert.True(Directory.Exists(Path.Combine(_dataDir, "browser-profile"))); // хостовая запись на месте
    }
}
