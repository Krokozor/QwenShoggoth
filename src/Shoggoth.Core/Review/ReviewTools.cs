using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Review;

/// <summary>
/// review_task — оформление вердикта ревью (DESIGN.md §9.2). Директор сначала
/// смотрит дифф git-тулзами, затем фиксирует вердикт. Воркерам тулза
/// запрещена через DeniedTools профиля.
/// </summary>
public static class ReviewTools
{
    public static void RegisterAll(InMemoryToolRegistry registry, ReviewService review)
    {
        registry.Register(new ReviewTaskTool(review));
    }
}

public sealed class ReviewTaskTool : ITool
{
    private readonly ReviewService _review;

    public ReviewTaskTool(ReviewService review) => _review = review;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.ReviewTask,
        Description = "Review a task in review status: approve (merge according to " +
                      "policy) or reject (return it to work with comments). " +
                      "Look at the diff with git_diff first.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"task_id":{"type":"string"},"verdict":{"type":"string","description":"approve or reject"},"comments":{"type":"string","description":"Review comments (required for reject)"}},"required":["task_id","verdict"]}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var taskId = ToolArguments.GetString(document, "task_id");
        var verdictText = ToolArguments.GetString(document, "verdict");
        var comments = ToolArguments.GetString(document, "comments");
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(verdictText))
        {
            return "Error: обязательны task_id и verdict";
        }

        if (!ReviewService.TryParseVerdict(verdictText, out var verdict))
        {
            return $"Error: неизвестный verdict '{verdictText}' (approve/reject)";
        }

        var result = await _review.ReviewAsync(taskId, verdict, comments, context.Actor, cancellationToken);
        return result.Success ? result.Message : $"Error: {result.Message}";
    }
}