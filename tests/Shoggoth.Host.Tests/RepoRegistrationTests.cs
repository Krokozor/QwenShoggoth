using Shoggoth.Core.Git;
using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// RepoRegistration: регистрация папки как репозитория при создании проекта
/// (диалог «Новый проект» в MainLayout). Plan — чистая логика: уникальное имя
/// из имени папки, сравнение путей с учётом регистра ОС. Register — I/O-склейка
/// (repos.json + горячее применение к контейнерам), паттерн Settings.razor.
/// </summary>
public class RepoRegistrationTests
{
    private static RepoConfig Repo(string name, string path) => new()
    {
        Name = name,
        Path = path,
    };

    [Fact]
    public void Plan_NewFolder_UsesFolderName()
    {
        var plan = RepoRegistration.Plan([], @"V:\code\my-project");

        Assert.NotNull(plan);
        Assert.Equal("my-project", plan.Name);
        Assert.Equal(Path.GetFullPath(@"V:\code\my-project"), plan.Path);
    }

    [Fact]
    public void Plan_NameTaken_AddsSuffix()
    {
        var existing = new[] { Repo("my-project", @"V:\code\other") };

        var plan = RepoRegistration.Plan(existing, @"V:\code\my-project");

        Assert.NotNull(plan);
        Assert.Equal("my-project-2", plan.Name);
    }

    [Fact]
    public void Plan_MultipleCollisions_IncrementsSuffix()
    {
        var existing = new[]
        {
            Repo("my-project", @"V:\code\a"),
            Repo("my-project-2", @"V:\code\b"),
        };

        var plan = RepoRegistration.Plan(existing, @"V:\code\my-project");

        Assert.NotNull(plan);
        Assert.Equal("my-project-3", plan.Name);
    }

    [Fact]
    public void Plan_FolderAlreadyRegistered_Null()
    {
        var existing = new[] { Repo("my-project", @"V:\code\my-project") };

        Assert.Null(RepoRegistration.Plan(existing, @"V:\code\my-project"));
    }

    [Fact]
    public void Plan_DifferentSeparators_SameFolder_Null()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Разделители и регистр — тема Windows-путей.
        }

        var existing = new[] { Repo("my-project", "V:/code/my-project") };

        Assert.Null(RepoRegistration.Plan(existing, @"V:\code\my-project"));
    }

    [Fact]
    public void Plan_FolderRegisteredDifferentCase_NullOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // На Unix регистр значим — это другой путь.
        }

        var existing = new[] { Repo("MyProject", @"V:\Code\MyProject") };

        Assert.Null(RepoRegistration.Plan(existing, @"v:\code\myproject"));
    }

    [Fact]
    public void Plan_TrailingSeparator_Normalized()
    {
        var plan = RepoRegistration.Plan([], @"V:\code\my-project\");

        Assert.NotNull(plan);
        Assert.Equal("my-project", plan.Name);
        Assert.Equal(@"V:\code\my-project", plan.Path);
    }

    [Fact]
    public void Plan_DriveRoot_FallsBackToRepo()
    {
        var plan = RepoRegistration.Plan([], @"V:\");

        Assert.NotNull(plan);
        Assert.Equal("repo", plan.Name);
    }

    [Fact]
    public void Plan_TrailingSeparatorRegistered_SameFolder_Null()
    {
        // Путь с хвостовым «\» (paste из проводника) — та же папка, что и без.
        var existing = new[] { Repo("my-project", @"V:\code\my-project") };

        Assert.Null(RepoRegistration.Plan(existing, @"V:\code\my-project\"));
    }

    [Fact]
    public void Plan_DoesNotMutateExisting()
    {
        var existing = new List<RepoConfig> { Repo("a", @"V:\code\a") };

        RepoRegistration.Plan(existing, @"V:\code\b");

        Assert.Single(existing);
    }
}
