using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;

namespace Shoggoth.Core.Tools;

internal enum ToolFailure
{
    None,
    Denied,
    Operation,
    ExitCode,
    Timeout,
}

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

    // Как и ReportOutput, состояние относится к одному последовательному вызову.
    internal ToolFailure Failure { get; set; }
    internal bool AllowEditHint { get; set; }

    internal string Fail(string message, ToolFailure failure = ToolFailure.Operation)
    {
        Failure = failure;
        return message;
    }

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

    /// <summary>
    /// Стейджинг картинки для «глаз модели» (TOOL_EXPANSION волна E, MULTIMODAL
    /// волна 3): тулза валидирует путь и зовёт StageImage(абсолютный путь) —
    /// провайдер (супервайзер) копирует байты в agents/&lt;id&gt;/uploads/ и
    /// добавляет ChatAttachment в <see cref="StagedImages"/>. AgentLoop после
    /// ВСЕГО батча tool-ответов инжектит user-сообщение с вложениями (картинки
    /// только в user-роли — MULTIMODAL правило 3 wire-формата; tool-роль
    /// картинку нести не может). Null — стейджинг недоступен (тесты).
    /// </summary>
    public Func<string, ChatAttachment?>? StageImage { get; set; }

    /// <summary>
    /// Картинки, стейдженые тулзами за этот ход (контекст per-turn — создаётся
    /// на каждый ход в BuildLoopRequest). AgentLoop инжектит их user-сообщением
    /// после батча tool-ответов и очищает список.
    /// </summary>
    public List<ChatAttachment> StagedImages { get; } = [];

    /// <summary>Актор для событий: "agent:&lt;id&gt;".</summary>
    public string Actor => Actors.Agent(AgentId.Value);
}
