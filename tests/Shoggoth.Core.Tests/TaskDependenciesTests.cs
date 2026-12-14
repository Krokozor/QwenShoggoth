using Shoggoth.Core.Board;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Storage;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tests;

public sealed class TaskDependenciesTests
{
    [Fact]
    public async Task Readiness_UpdatesWithoutAssigningOrReopeningAndRejectsCycles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new JsonFileStore(root.FullName);
            using var events = new FileEventLog(store);
            var board = new KanbanService(new JsonTaskBoard(store), events);
            var a = board.Create("A");
            var b = board.Create("B", dependencies: [a.Id, a.Id]);
            var create = new CreateTaskTool(board);
            await create.ExecuteAsync($$"""{"title":"C","depends_on":["{{a.Id}}"]}""",
                new ToolContext { AgentId = new("boss") });
            var c = board.List().Single(x => x.Title == "C");
            Assert.Equal(a.Id, Assert.Single(c.DependsOn));
            var d = board.Create("D");
            var tool = new ListTasksTool(board);
            var context = new ToolContext { AgentId = new("boss") };
            Task<string> Ready() => tool.ExecuteAsync("""{"ready_only":true}""", context);
            var initial = await Ready();
            Assert.Contains(a.Id, initial);
            Assert.Contains(d.Id, initial);
            Assert.DoesNotContain(b.Id, initial);
            Assert.DoesNotContain(c.Id, initial);
            Assert.Throws<InvalidOperationException>(() =>
                board.Update(a.Id, "bad", null, null, null, "human", dependencies: [b.Id]));
            Assert.Equal("A", board.Find(a.Id)!.Title);
            Assert.Throws<InvalidOperationException>(() => board.Create("unknown", dependencies: ["T-99"]));
            board.Assign(d.Id, new("worker"), "human");
            board.Move(a.Id, TaskStatus.Review, "human");
            board.Move(a.Id, TaskStatus.Done, "human");
            var ready = await Ready();
            Assert.Contains(b.Id, ready);
            Assert.Contains(c.Id, ready);
            Assert.DoesNotContain(d.Id, ready);
            board.Move(b.Id, TaskStatus.InProgress, "human");
            var persisted = new JsonTaskBoard(store).Load();
            Assert.Single(persisted.Single(card => card.Id == b.Id).DependsOn);
            // Simulate restored/imported history on a detached copy; the live board keeps A in Done.
            persisted.Single(card => card.Id == a.Id).Status = TaskStatus.Backlog;
            var state = TaskDependencies.Evaluate(persisted);
            Assert.False(state[c.Id].Ready);
            Assert.Contains(a.Id, state[b.Id].Reason);
            Assert.Equal(TaskStatus.InProgress, persisted.Single(card => card.Id == b.Id).Status);
        }
        finally { root.Delete(true); }
    }
}
