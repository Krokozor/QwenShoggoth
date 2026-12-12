using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Tools.Management;

public sealed class GuidanceTool(ProjectGuidance guidance, KanbanService board) : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "project_guidance",
        Description = "rules — до пяти правил проекта с проверкой источника в своей рабочей копии. filter — часть пути или символа.",
        ParametersJsonSchema = """{"type":"object","properties":{"action":{"enum":["rules"]},"filter":{"type":"string"}},"required":["action"]}"""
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
