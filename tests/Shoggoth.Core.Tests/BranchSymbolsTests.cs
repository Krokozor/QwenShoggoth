using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;

namespace Shoggoth.Core.Tests;

public sealed partial class CoreReviewTests
{
    [Fact]
    public async Task BranchSymbols_RejectsOutsidePathsBeforeStartingTheServer()
    {
        var tool = new BranchSymbolsTool("missing.exe", null);
        var context = new ToolContext { WorkDir = _root, AgentId = new("alice") };
        var answer = await tool.ExecuteAsync("""{"action":"outline","path":"../private.cs"}""", context);
        Assert.Contains("путь", answer);
        File.WriteAllText(Path.Combine(_root, "Api.cs"), "class Api {}");
        answer = await tool.ExecuteAsync("""{"action":"outline","path":"Api.cs"}""", context);
        Assert.Contains("grep", answer);
    }

    private sealed class LspFactAttribute : FactAttribute
    {
        public LspFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHOGGOTH_AGENT_LSP")))
                Skip = "Set SHOGGOTH_AGENT_LSP to test a real C# server.";
        }
    }

    [LspFact]
    public async Task BranchSymbols_IndexIsLocalToEachGitWorktree()
    {
        var repo = await InitRepo();
        File.WriteAllText(Path.Combine(repo, "Example.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(repo, "Api.cs"), "public static class Api { public static int Get() => 5; }");
        Assert.True((await _git.CommitAsync(repo, "api")).Success);
        var project = Standalone();
        var tool = new BranchSymbolsTool(Environment.GetEnvironmentVariable("SHOGGOTH_AGENT_LSP")!,
            Environment.GetEnvironmentVariable("SHOGGOTH_AGENT_LSP_CONFIG"));
        async Task<string> Find(string name)
        {
            var task = project.Kanban.Create(name, repo: "repo");
            var agent = Worker(project);
            await project.Supervisor.AssignTask(agent, task.Id, notify: false);
            var dir = project.Supervisor.GetSession(agent).WorkDir!;
            File.WriteAllText(Path.Combine(dir, name + ".cs"), $"class {name} {{ int Value => Api.Get(); }}");
            var context = new ToolContext { AgentId = agent, WorkDir = dir };
            if (name == "First")
            {
                var outline = await tool.ExecuteAsync("""{"action":"outline","path":"Api.cs"}""", context);
                Assert.True(outline.Contains("Get"), outline);
                var definition = await tool.ExecuteAsync("""{"action":"definition","path":"First.cs","line":1,"column":32}""", context);
                Assert.True(definition.Contains("Api.cs"), definition);
            }
            return await tool.ExecuteAsync("""{"action":"references","path":"Api.cs","line":1,"column":45}""", context);
        }

        var first = await Find("First");
        var second = await Find("Second");
        Assert.True(first.Contains("First.cs"), first);
        Assert.DoesNotContain("Second.cs", first);
        Assert.True(second.Contains("Second.cs"), second);
        Assert.DoesNotContain("First.cs", second);
    }
}
