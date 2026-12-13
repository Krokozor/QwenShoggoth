using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Tools.Management;

public sealed class TaskSkillTool(KanbanService board, TaskSkills skills) : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "task_skill",
        Description = "Read the Markdown instructions selected for your current assignment. Takes no path or skill ID.",
        ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}"""
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var card = context.TaskId is { } id ? board.Find(id) : null;
        if (card == null || card.Assignee != context.AgentId)
            return Task.FromResult("Error: нет текущего назначения.");

        return Task.FromResult(skills.Read(card.SkillId));
    }
}
