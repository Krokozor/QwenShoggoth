using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Tools.Management;

public sealed class GuidanceTool(ProjectGuidance guidance, KanbanService board) : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "project_guidance",
        Description = "Read up to five project rules. Each source file is checked against its saved hash in your working copy. Verify stale sources before relying on them.",
        ParametersJsonSchema = """{"type":"object","properties":{"action":{"type":"string","enum":["rules"],"description":"Read the project rules."},"filter":{"type":"string","description":"Substring of a source path or symbol name."}},"required":["action"]}"""
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var args = ToolArguments.Parse(argumentsJson);
        if (context.TaskId != null && board.Find(context.TaskId)?.Assignee != context.AgentId)
            return Task.FromResult("Error: назначение изменилось.");
        if (context.WorkDir == null) return Task.FromResult("Error: нужна рабочая копия.");
        return Task.FromResult(ToolArguments.GetString(args, "action") == "rules"
            ? guidance.ForReader(context.WorkDir, ToolArguments.GetString(args, "filter"))
            : "Error: укажите rules.");
    }
}
