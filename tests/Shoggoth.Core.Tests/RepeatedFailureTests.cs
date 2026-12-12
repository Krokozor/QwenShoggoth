using Shoggoth.Core.Agents;
using Shoggoth.Core.Git;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Infrastructure.Git;

namespace Shoggoth.Core.Tests;

public sealed class RepeatedFailureTests
{
    [Fact]
    public async Task AcrossTurns_NormalizesArgumentsAndWarnsOnceUntilFilesChange()
    {
        var dir = Directory.CreateTempSubdirectory("shoggoth-repeat-");
        try
        {
            var git = new GitService();
            Assert.True((await git.RunAsync(dir.FullName, ["init", "-b", "main"])).Success);
            var workspace = new GitWorkspace(git, [], dir.FullName);
            var registry = new InMemoryToolRegistry();
            registry.Register(new EditFileTool());
            var observer = new RepeatedFailureObserver();
            var warnings = new List<string>();
            async Task Attempt(bool reverse)
            {
                var scripted = new ScriptedLlmClient();
                scripted.EnqueueToolCall("edit_file", reverse
                    ? """{"new_string":"y","old_string":"x","path":"missing.txt"}"""
                    : """{"path":"missing.txt", "old_string":"x","new_string":"y"}""");
                scripted.EnqueueText("done");
                var request = new AgentLoopRequest
                {
                    Llm = scripted, ToolRegistry = registry, Conversation = [], Tools = registry.Definitions,
                    Context = new ToolContext { AgentId = new("worker"), WorkDir = dir.FullName },
                    FailureObserver = observer, Workspace = workspace, RepeatedFailure = warnings.Add
                };
                var finished = false;
                await foreach (var ev in new AgentLoop().RunAsync(request))
                    if (ev is AgentDoneEvent) finished = true;
                Assert.True(finished);
            }
            await Attempt(false);
            await Attempt(true);
            Assert.Empty(warnings);
            await Attempt(false);
            await Attempt(false);
            Assert.Contains("edit_file", Assert.Single(warnings));
            File.WriteAllText(Path.Combine(dir.FullName, "fix.cs"), "changed");
            await Attempt(false);
            Assert.Null(observer.Warning);
            Assert.Single(warnings);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(50)]
    public void Threshold_ChangesOnAnExistingObserverAndCountsWholeCycles(int threshold)
    {
        var settings = new Runtime.HostRuntimeOptions();
        var observer = new RepeatedFailureObserver(settings);
        string? Attempt(string error) => observer.Record("T", "edit_file", "{}", error, "same");
        Assert.Null(Attempt("A"));
        settings.RepeatWarningThreshold = threshold;
        for (var i = 1; i < threshold; i++) Assert.Null(Attempt("A"));
        Assert.Contains(threshold.ToString(), Attempt("A"));
        Assert.Null(Attempt("A"));
        observer.Reset();
        for (var i = 1; i < threshold; i++)
        {
            Assert.Null(Attempt("A"));
            Assert.Null(Attempt("B"));
        }
        Assert.Null(Attempt("A"));
        Assert.Contains(threshold.ToString(), Attempt("B"));
        settings.RepeatWarningThreshold = 3;
        Assert.Null(observer.Warning);
        Assert.Null(Attempt("B"));
    }

    [Fact]
    public void AlternatingErrors_IgnorePollsRestartsAndResetAfterProgress()
    {
        var observer = new RepeatedFailureObserver();
        string? Attempt(string command, string result) => observer.Record("T", "shell",
            $$"""{"command":"{{command}}"}""", result, "same");
        foreach (var ignored in new[] { "sleep 1", "restart service", "get-process foo", "git status" })
            Assert.True(RepeatedFailureObserver.Ignored("shell", System.Text.Json.JsonSerializer.Serialize(new { command = ignored })));
        for (var i = 0; i < 2; i++)
        {
            Assert.Null(Attempt("build", "failed A"));
            Assert.Null(Attempt("test", "failed B"));
        }
        Assert.Null(Attempt("build", "failed A"));
        Assert.Contains("failed B", Attempt("test", "failed B"));
        observer.Reset();
        Assert.Null(observer.Warning);
        Assert.Null(Attempt("build", "failed A"));
    }
}
