using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;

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

    /// <summary>
    /// Сохранить артефакт (полный вывод тулзы) вне контекста модели: контент →
    /// абсолютный путь файла. Реализует супервайзер (data/agents/&lt;id&gt;/attachments/,
    /// IAgentStore.SaveAttachment). Null — сохранение недоступно (тесты/прямой запуск).
    /// </summary>
    public Func<string, string>? SaveAttachment { get; init; }

    /// <summary>
    /// Путь внутри каталога данных агента (data/agents/&lt;id&gt;/&lt;relative&gt;):
    /// логи detach-процессов и т.п. Null — недоступен (тесты/прямой запуск).
    /// </summary>
    public Func<string, string>? ResolveAgentPath { get; init; }

    /// <summary>
    /// Донести фрагмент вывода тулзы до живой видимости (TOOL_VISIBILITY
    /// волна 3): shell стримит сюда чанки stdout/stderr. AgentLoop привязывает
    /// колбэк на каждом вызове (с callId из AgentLoopRequest.ToolOutputSink);
    /// вызовы последовательны, мутация между ними безопасна.
    /// Null — стрим не привязан (тесты/прямой запуск цикла).
    /// </summary>
    public Action<string>? ReportOutput { get; set; }

    /// <summary>Актор для событий: "agent:&lt;id&gt;".</summary>
    public string Actor => Actors.Agent(AgentId.Value);
}