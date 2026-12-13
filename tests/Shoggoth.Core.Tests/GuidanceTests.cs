using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Core.Tests;

public sealed class GuidanceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-guidance-");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public async Task Rule_IsRecheckedAgainstEachReaderAndCanBeUpdatedOrRemoved()
    {
        var a = _root.CreateSubdirectory("branch-a").FullName;
        var b = _root.CreateSubdirectory("branch-b").FullName;
        var path = "McpToolRegistrar.cs";
        foreach (var dir in new[] { a, b }) File.WriteAllText(Path.Combine(dir, path), "class McpToolRegistrar {}");
        var project = _root.CreateSubdirectory("project").FullName;
        var rules = new ProjectGuidance(project);
        var saved = rules.Save(null, a, "Keep existing operations", path, "McpToolRegistrar", "RegistrationTests");
        Assert.Empty(new ProjectGuidance(b).List());
        Assert.Throws<InvalidOperationException>(() => rules.Save(null, a, "rule", "../branch-b/" + path, "class", "Test"));
        File.AppendAllText(Path.Combine(a, path), " // changed");
        var store = new JsonFileStore(project);
        using var events = new FileEventLog(store);
        var board = new KanbanService(new JsonTaskBoard(store), events);
        var tool = new GuidanceTool(new ProjectGuidance(project), board);
        async Task<string> Read(string branch) => await tool.ExecuteAsync("""{"action":"rules"}""",
            new ToolContext { AgentId = new("new-worker"), WorkDir = branch });
        var changed = await Read(a);
        Assert.Contains("Перепроверить", changed);
        Assert.DoesNotContain("Keep existing operations", changed);
        Assert.Contains("Keep existing operations", await Read(b));
        rules.Save(saved, a, "Review registration", path, "McpToolRegistrar", "OtherTest");
        Assert.Contains("Review registration", rules.ForReader(a));
        Assert.Throws<InvalidOperationException>(() => rules.Remove(saved));
        rules.Remove(Assert.Single(rules.List()));
        Assert.Empty(new ProjectGuidance(project).List());
    }
}
