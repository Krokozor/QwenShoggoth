using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Контекст исполнения тулзы (аналог ToolContext в QP, DESIGN.md §16.6):
/// агент, рабочая директория, задача. WorkDir — worktree агента
/// (git-сегрегация, Phase 2); null — не настроен.
/// </summary>
public sealed class ToolContext
{
    public required AgentId AgentId { get; init; }

    public string? WorkDir { get; init; }

    public string? TaskId { get; init; }

    /// <summary>Актор для событий: "agent:&lt;id&gt;".</summary>
    public string Actor => $"agent:{AgentId.Value}";
}