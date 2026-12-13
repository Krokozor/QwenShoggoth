using Shoggoth.Core.Board;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Core.Tests;

public sealed class TaskSkillTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-skill-");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public async Task Assignment_OnlyAdvertisesOneSkillAndRechecksTheBindingOnDemand()
    {
        foreach (var name in new[] { "mcp", "ui" })
            File.WriteAllText(Path.Combine(_root.CreateSubdirectory(name).FullName, "SKILL.md"),
                $"# {name}\nShort {name}\n\nOwner and example\nFull {name} " + new string('x', 3000));
        var skills = new TaskSkills(_root.FullName);
        var store = new JsonFileStore(_root.FullName);
        using var events = new FileEventLog(store);
        var board = new KanbanService(new JsonTaskBoard(store), events);
        var id = board.Create("check").Id;
        board.Assign(id, new("worker"), "human");
        var card = board.SetTaskSkill(id, "mcp", "human", board.Find(id)!.Revision);
        var hint = skills.Hint(card.SkillId);
        Assert.Contains("Short mcp", hint);
        Assert.DoesNotContain("Full", hint);
        Assert.DoesNotContain("Short ui", hint);
        Assert.Contains("task_skill", hint);
        Assert.True(hint.Length < 200);
        var tool = new TaskSkillTool(board, skills);
        var context = new ToolContext { AgentId = new("worker"), TaskId = id };
        Task<string> Read() => tool.ExecuteAsync("{}", context);
        var mcp = await Read();
        Assert.Contains("Full mcp", mcp);
        Assert.DoesNotContain("Full ui", mcp);
        board.SetTaskSkill(id, "ui", "human", card.Revision);
        Assert.Throws<InvalidOperationException>(() => board.SetTaskSkill(id, null, "human", card.Revision));
        Assert.Contains("Full ui", await Read());
        board.Assign(id, new("other"), "human");
        Assert.StartsWith("Error:", await Read());
    }
}
