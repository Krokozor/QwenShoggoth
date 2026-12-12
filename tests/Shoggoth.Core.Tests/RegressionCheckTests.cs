using Shoggoth.Core.Git;
using Shoggoth.Core.Review;
using Shoggoth.Infrastructure.Shell;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed partial class CoreReviewTests
{
    [Theory]
    [InlineData("Passed", "Passed", false)]
    [InlineData("Failed", "Passed", true)]
    [InlineData("Failed", "Failed", false)]
    [InlineData("Failed", "NotExecuted", false)]
    public void Regression_RequiresAnActualFailToPassAndListsBrokenNeighbours(string before, string after, bool proof)
    {
        var old = new Dictionary<string, string> { ["Bug"] = before, ["Existing"] = "Passed" };
        var current = new Dictionary<string, string> { ["Bug"] = after, ["Existing"] = "Failed" };
        var result = RegressionComparison.Compare("Bug", old, current);
        Assert.Equal(proof, result.Reproduced);
        Assert.Equal(["Existing"], result.Regressed);
    }

    [Fact]
    public async Task Regression_RealGitAndTrxRunOnlyTestFileAgainstBase()
    {
        var repo = await InitRepo();
        _repos[0] = new RepoConfig
        {
            Name = "repo", Path = repo,
            MergeCheckCommand = "dotnet test --logger trx --results-directory {results}"
        };
        File.WriteAllText(Path.Combine(repo, "Example.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RestoreSources>$(MSBuildThisFileDirectory)</RestoreSources>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(repo, "Api.cs"), "class Api { public const int Value = 0; }");
        Assert.True((await _git.CommitAsync(repo, "old")).Success);
        var project = Standalone();
        var task = project.Kanban.Create("Bug", repo: "repo");
        var agent = Worker(project);
        await project.Supervisor.AssignTask(agent, task.Id, notify: false);
        var dir = project.Supervisor.GetSession(agent).WorkDir!;
        File.WriteAllText(Path.Combine(dir, "Api.cs"), "class Api { public const int Value = 1; }");
        Directory.CreateDirectory(Path.Combine(dir, "tests"));
        File.WriteAllText(Path.Combine(dir, "tests", "BugTests.cs"), """
            using Xunit;
            public class BugTests {
                [Fact] public void Repro() => Assert.Equal(1, Api.Value);
                [Fact] public void Control() { }
            }
            """);
        Assert.True((await _git.CommitAsync(dir, "candidate")).Success);
        project.Kanban.Move(task.Id, TaskStatus.Review, "human");
        var shell = new ShellService();
        var review = project.Review;
        var result = await review.CheckRegressionAsync(task.Id, "tests/BugTests.cs", "BugTests.Repro", shell, _repos[0]);
        Assert.True(result.Comparison?.Reproduced, result.Message);
        var empty = await review.CheckRegressionAsync(task.Id, "tests/BugTests.cs", "BugTests.Control", shell, _repos[0]);
        Assert.False(empty.Comparison?.Reproduced);
        File.WriteAllText(Path.Combine(dir, "Api.cs"), "class Api { public const int NewValue = 1; }");
        File.WriteAllText(Path.Combine(dir, "tests", "BugTests.cs"),
            "using Xunit; public class BugTests { [Fact] public void Repro() => Assert.Equal(1, Api.NewValue); }");
        Assert.True((await _git.CommitAsync(dir, "incompatible API")).Success);
        var incompatible = await review.CheckRegressionAsync(task.Id, "tests/BugTests.cs", "BugTests.Repro", shell, _repos[0]);
        Assert.Null(incompatible.Comparison);
        Assert.Contains("Сравнение невозможно", incompatible.Message);
        Assert.False(await review.IsCurrentAsync(result.Inputs));
        Assert.Equal(3, review.RegressionHistory(task.Id).Count);
        Assert.Empty(Directory.GetDirectories(Path.Combine(project.WorkspaceDir, "_checks")));
        Assert.Contains("= 0", File.ReadAllText(Path.Combine(repo, "Api.cs")));
    }
}
