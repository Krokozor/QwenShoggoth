using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools.Images;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Core.Tools.Management;

/// <summary>
/// Менеджмент-тулзы директора (DESIGN.md §3.3): директор — обычный агент,
/// управление канбаном и агентами — через тулзы. Регистрируются ПОСЛЕ
/// построения супервайзера (тулзы ссылаются на него — циклическая зависимость
/// разрешается поздней регистрацией в мутабельный реестр).
/// </summary>
public static class ManagementTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        KanbanService kanban,
        AgentSupervisor supervisor,
        PinnedFilesService pinnedFiles,
        TaskHistoryService history)
    {
        registry.Register(new CreateTaskTool(kanban));
        registry.Register(new ListTasksTool(kanban));
        registry.Register(new MoveTaskTool(kanban));
        registry.Register(new TaskHistoryTool(history));
        registry.Register(new AssignTaskTool(kanban, supervisor));
        registry.Register(new SpawnAgentTool(supervisor));
        registry.Register(new KillAgentTool(supervisor));
        registry.Register(new SendToAgentTool(supervisor));
        registry.Register(new ListAgentsTool(supervisor));
        registry.Register(new SetSlotPriorityTool(supervisor));
        registry.Register(new SetWorkDirTool(supervisor));
        registry.Register(new AgentStatusTool(supervisor));
        registry.Register(new ReadAgentTool(supervisor));
        registry.Register(new DelegateTaskTool(supervisor));
        registry.Register(new PinFileTool(pinnedFiles, supervisor));
        registry.Register(new UnpinFileTool(pinnedFiles, supervisor));
    }
}

public sealed class CreateTaskTool : ITool
{
    private readonly KanbanService _kanban;

    public CreateTaskTool(KanbanService kanban) => _kanban = kanban;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.CreateTask,
        Description = "Создать задачу в бэклоге канбана. Возвращает id задачи.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"title":{"type":"string","description":"Название задачи"},"description":{"type":"string","description":"Что и зачем нужно сделать"},"priority":{"type":"integer","description":"Приоритет: больше — выше"},"depends_on":{"type":"array","items":{"type":"string"}}},"required":["title"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var title = ToolArguments.GetString(document, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult("Error: обязателен параметр title");
        }

        var card = _kanban.Create(
            title,
            context.Actor,
            description: ToolArguments.GetString(document, "description") ?? "",
            priority: ToolArguments.GetInt(document, "priority"),
            dependencies: ToolArguments.GetStringArray(document, "depends_on"));
        return Task.FromResult($"Задача {card.Id} создана в бэклоге: {card.Title}");
    }
}

public sealed class ListTasksTool : ITool
{
    private readonly KanbanService _kanban;

    public ListTasksTool(KanbanService kanban) => _kanban = kanban;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.ListTasks,
        Description = "Список задач канбана по статусу (backlog/in_progress/review/done/blocked) или одна актуальная карточка с описанием и критериями по task_id. ready_only — свободные задачи без открытых зависимостей.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"ready_only":{"type":"boolean"},"status":{"type":"string","description":"Фильтр по статусу"},"task_id":{"type":"string","description":"Детали одной задачи вместо списка. Без status."}}}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var statusText = ToolArguments.GetString(document, "status");
        var taskId = ToolArguments.GetString(document, "task_id");
        var readyOnly = ToolArguments.GetBool(document, "ready_only");
        var all = _kanban.List();
        var readiness = TaskDependencies.Evaluate(all);
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            if (readyOnly || !string.IsNullOrWhiteSpace(statusText))
            {
                return Task.FromResult("Error: укажите task_id или status по отдельности");
            }

            var card = all.FirstOrDefault(c => c.Id == taskId);
            return Task.FromResult(card is null
                ? $"Error: задача {taskId} не найдена"
                : $"{card.Id} [{card.Status}] {card.Title}\nОписание:\n{card.Description}" +
                  $"\nКритерии приёмки:\n{card.AcceptanceCriteria}\n{readiness[card.Id].Reason}");
        }

        TaskStatus? status = null;
        if (!string.IsNullOrWhiteSpace(statusText))
        {
            if (!TaskStatusParser.TryParse(statusText, out var parsed))
            {
                return Task.FromResult($"Error: неизвестный статус '{statusText}'");
            }

            status = parsed;
        }

        var cards = all.Where(card => (status == null || card.Status == status) &&
            (!readyOnly || readiness[card.Id].Ready)).OrderByDescending(card => card.Priority).ToList();
        if (cards.Count == 0)
        {
            return Task.FromResult("Задач нет.");
        }

        var lines = cards.Select(card =>
            $"{card.Id} [{card.Status}] {card.Title}" +
            (card.Assignee is { } assignee ? $" (исполнитель: {assignee.Value})" : "") +
            (card.DependsOn.Length > 0 ? $" · {readiness[card.Id].Reason}" : ""));
        return Task.FromResult(string.Join("\n", lines));
    }
}

public sealed class MoveTaskTool : ITool
{
    private readonly KanbanService _kanban;

    public MoveTaskTool(KanbanService kanban) => _kanban = kanban;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.MoveTask,
        Description =
            "Передвинуть задачу между колонками канбана. Всегда передавай " +
            "короткую причину (reason) — она попадает в журнал карточки, и " +
            "человек видит, почему задача переезжает (в т.ч. туда-обратно).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"task_id":{"type":"string"},"status":{"type":"string","description":"Новый статус: backlog/in_progress/review/done/blocked"},"reason":{"type":"string","description":"Короткая причина перемещения (одно предложение) — в журнал карточки"}},"required":["task_id","status"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var taskId = ToolArguments.GetString(document, "task_id");
        var statusText = ToolArguments.GetString(document, "status");
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(statusText))
        {
            return Task.FromResult("Error: обязательны task_id и status");
        }

        if (!TaskStatusParser.TryParse(statusText, out TaskStatus status))
        {
            return Task.FromResult($"Error: неизвестный статус '{statusText}'");
        }

        var reason = ToolArguments.GetString(document, "reason");
        var card = _kanban.Move(taskId, status, context.Actor, reason);
        return card is null
            ? Task.FromResult($"Error: задача {taskId} не найдена")
            : Task.FromResult($"Задача {card.Id} → {card.Status}");
    }
}

/// <summary>
/// Журнал карточки (CARD_JOURNAL): создание, перемещения с причинами,
/// назначения, ревью. Директор видит, почему задача прыгает туда-сюда,
/// не читая глобальный журнал событий.
/// </summary>
public sealed class TaskHistoryTool : ITool
{
    private readonly TaskHistoryService _history;

    public TaskHistoryTool(TaskHistoryService history) => _history = history;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.TaskHistory,
        Description =
            "Журнал карточки канбана: создание, перемещения (с причинами), " +
            "назначения, ревью — хронология «почему задача переезжала». " +
            "Новые записи сверху.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"task_id":{"type":"string"},"last":{"type":"integer","description":"Сколько последних записей (по умолчанию 10)"}},"required":["task_id"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var taskId = ToolArguments.GetString(document, "task_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return Task.FromResult("Error: обязателен task_id");
        }

        var last = ToolArguments.GetInt(document, "last", 10);
        if (last <= 0)
        {
            last = 10;
        }

        var entries = _history.ForTask(taskId, last);
        if (entries.Count == 0)
        {
            return Task.FromResult($"Задача {taskId}: журнал пуст или задача не найдена.");
        }

        var lines = entries.Select(entry =>
        {
            var line = $"{entry.Timestamp:dd.MM HH:mm} · {entry.Summary} ({entry.Actor})";
            return string.IsNullOrWhiteSpace(entry.Reason)
                ? line
                : $"{line} — «{entry.Reason}»";
        });
        return Task.FromResult(string.Join("\n", lines));
    }
}

public sealed class AssignTaskTool : ITool
{
    private readonly KanbanService _kanban;
    private readonly AgentSupervisor _supervisor;

    public AssignTaskTool(KanbanService kanban, AgentSupervisor supervisor)
    {
        _kanban = kanban;
        _supervisor = supervisor;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.AssignTask,
        Description = "Назначить задачу агенту (по id или имени). Агент получит уведомление и проснётся.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"task_id":{"type":"string"},"agent":{"type":"string","description":"Id или имя агента"}},"required":["task_id","agent"]}""",
    };

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var taskId = ToolArguments.GetString(document, "task_id");
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(agentRef))
        {
            return "Error: обязательны task_id и agent";
        }

        if (_kanban.Find(taskId) is null)
        {
            return $"Error: задача {taskId} не найдена";
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return $"Error: агент '{agentRef}' не найден";
        }

        try
        {
            await _supervisor.AssignTask(session.Agent.Id, taskId, context.Actor,
                cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }
        return $"Задача {taskId} назначена агенту {session.Agent.Name} ({session.Agent.Id.Value})";
    }
}

public sealed class SpawnAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SpawnAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.SpawnAgent,
        Description =
            "Заспавнить агента по профилю. Возвращает id агента. " +
            "Передай task_id для работы по карточке и при необходимости task_note " +
            "с уточнением. Агент получит описание, критерии и уточнение одним сообщением. " +
            "Для самостоятельного задания используй first_message (заменяет текст карточки).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"profile_id":{"type":"string"},"name":{"type":"string"},"persistent":{"type":"boolean","description":"Персистентный (живёт между задачами)"},"task_note":{"type":"string","description":"Уточнение к task_id. Несовместимо с first_message."},"first_message":{"type":"string","description":"Полное задание вместо текста карточки. Укажи цель, пути, критерии приёмки и ограничения."},"task_id":{"type":"string","description":"Опционально: карточка канбана, с которой связать агента"},"slot_priority":{"type":"integer","description":"Приоритет на серверные слоты: при нехватке слотов агенты с большим приоритетом обслуживаются раньше (0 — обычный)"}},"required":["profile_id"]}""",
    };

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var profileId = ToolArguments.GetString(document, "profile_id");
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return "Error: обязателен profile_id";
        }

        var name = ToolArguments.GetString(document, "name") ?? profileId;
        var persistent = ToolArguments.GetBool(document, "persistent");
        var taskId = ToolArguments.GetString(document, "task_id");
        var firstMessage = ToolArguments.GetString(document, "first_message");
        var taskNote = ToolArguments.GetString(document, "task_note");
        if (!string.IsNullOrWhiteSpace(taskNote)
            && (string.IsNullOrWhiteSpace(taskId) || !string.IsNullOrWhiteSpace(firstMessage)))
        {
            return "Error: task_note требует task_id и не совмещается с first_message";
        }

        var slotPriority = ToolArguments.GetInt(document, "slot_priority");

        AgentId id;
        try
        {
            id = await _supervisor.SpawnAndAssignAsync(
                profileId, name, persistent, taskId, context.Actor, slotPriority, context.AgentId,
                notify: string.IsNullOrWhiteSpace(firstMessage), taskNote: taskNote,
                cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }

        if (!string.IsNullOrWhiteSpace(firstMessage))
        {
            // Первое сообщение = задание. Агент просыпается на нём и начинает
            // работать сразу, не угадывая, что от него хотят.
            _supervisor.Send(id, firstMessage, from: context.Actor);
        }

        return $"Агент '{name}' заспавнен: id={id.Value}" +
               (taskId is null ? "" : $", задача {taskId} назначена") +
               (slotPriority != 0 ? $", приоритет слотов {slotPriority}" : "");
    }
}

public sealed class KillAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public KillAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.KillAgent,
        Description = "Убить агента (сессия удаляется, история остаётся на диске).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"}},"required":["agent"]}""",
    };

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(agentRef))
        {
            return "Error: обязателен agent";
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return $"Error: агент '{agentRef}' не найден";
        }

        // TEAM_SETUP: залоченные ноды директор не трогает — защита «хороших»
        // агентов с ценным промптом от случайного kill_agent. Человек убивает
        // залоченного через UI с подтверждением (там лока обходима).
        if (session.Agent.Locked)
        {
            return $"Error: агент '{session.Agent.Name}' залочен владельцем — " +
                   "удаление заблокировано. Разлокай ноду в UI, если она больше не нужна.";
        }

        var killed = await _supervisor.Kill(session.Agent.Id, cancellationToken);
        return killed
            ? $"Агент {session.Agent.Name} ({session.Agent.Id.Value}) убит"
            : $"Error: не удалось убить агента";
    }
}

public sealed class SendToAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SendToAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.SendToAgent,
        Description = "Отправить сообщение агенту (по id или имени). Агент проснётся и обработает его.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"},"text":{"type":"string","description":"Текст сообщения"},"attachments":{"type":"array","items":{"type":"string"},"description":"Пути картинок для вложения (data-root-относительные: agents/<id>/uploads/... или agents/<id>/attachments/...). Только свои файлы, только png/jpeg/gif/webp."}},"required":["agent","text"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        var text = ToolArguments.GetString(document, "text");
        if (string.IsNullOrWhiteSpace(agentRef) || string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult("Error: обязательны agent и text");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        // MULTIMODAL (волна 3): вложения — только свои картинки (песочница
        // agents/<отправителя>/). Любитый невалидный путь → ошибка, сообщение
        // НЕ уходит (агент поправит; частичной отправки без двусмысленности).
        var paths = ToolArguments.GetStringArray(document, "attachments");
        List<ChatAttachment>? attachments = null;
        if (paths is { Count: > 0 })
        {
            attachments = [];
            foreach (var path in paths)
            {
                if (!TryBuildAttachment(path, context, out var attachment, out var error))
                {
                    return Task.FromResult($"Error: вложение — {error}");
                }

                attachments.Add(attachment);
            }
        }

        _supervisor.Send(session.Agent.Id, text, context.Actor, attachments: attachments);
        var suffix = attachments is { Count: > 0 } ? $" (+{attachments.Count} вл.)" : string.Empty;
        return Task.FromResult($"Сообщение отправлено агенту {session.Agent.Name}{suffix}");
    }

    /// <summary>
    /// Валидация пути вложения (песочница отправителя + whitelist картинок) и
    /// сборка ChatAttachment. Размер — из файла, если резолвер доступен (тесты/
    /// прямой запуск без стора — 0; клиент при инлайне всё равно прочитает байты
    /// или деградирует).
    /// </summary>
    private static bool TryBuildAttachment(
        string path,
        ToolContext context,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ChatAttachment? attachment,
        out string? error)
    {
        attachment = null;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "пустой путь";
            return false;
        }

        var normalized = path.Replace('\\', '/');
        var prefix = $"agents/{context.AgentId.Value}/";
        if (normalized.Contains("..", StringComparison.Ordinal)
            || !normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = $"{path}: вне каталога отправителя (ожидался {prefix}…)";
            return false;
        }

        if (!ImageMimes.TryGet(normalized, out var mime))
        {
            error = $"{path}: не картинка (png/jpeg/gif/webp)";
            return false;
        }

        long size = 0;
        var agentRelative = normalized[prefix.Length..];
        var absolute = context.ResolveAgentPath?.Invoke(agentRelative);
        if (absolute is not null && File.Exists(absolute))
        {
            size = new FileInfo(absolute).Length;
        }

        attachment = new ChatAttachment
        {
            Path = normalized,
            Mime = mime,
            SizeBytes = size,
            Caption = System.IO.Path.GetFileName(normalized),
        };
        return true;
    }
}

public sealed class ListAgentsTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public ListAgentsTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.ListAgents,
        Description = "Список живых агентов: id, имя, состояние, задача, последний отчёт.",
        ParametersJsonSchema = """{"type":"object","properties":{}}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        var sessions = _supervisor.Sessions;
        if (sessions.Count == 0)
        {
            return Task.FromResult("Агентов нет.");
        }

        var lines = sessions.Select(session =>
        {
            var line = $"{session.Agent.Id.Value} {session.Agent.Name} [{session.Agent.State}] " +
                       $"профиль={session.Agent.ProfileId}";
            if (session.Agent.SlotPriority != 0)
            {
                line += $" приоритет_слотов={session.Agent.SlotPriority}";
            }

            if (session.Agent.CurrentTaskId is { } task)
            {
                line += $" задача={task}";
            }

            if (session.LastReport is { } report)
            {
                line += $" отчёт: {Truncate(report, 80)}";
            }

            return line;
        });
        return Task.FromResult(string.Join("\n", lines));
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// Изменить приоритет агента на серверные слоты (DESIGN.md §5.2):
/// при нехватке слотов endpoint'а агенты с большим приоритетом
/// обслуживаются раньше.
/// </summary>
public sealed class SetSlotPriorityTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SetSlotPriorityTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.SetSlotPriority,
        Description = "Изменить приоритет агента на серверные слоты (больше — раньше при нехватке слотов).",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"},"priority":{"type":"integer","description":"Новый приоритет (0 — обычный)"}},"required":["agent","priority"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(agentRef))
        {
            return Task.FromResult("Error: обязателен agent");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        var priority = ToolArguments.GetInt(document, "priority");
        _supervisor.SetSlotPriority(session.Agent.Id, priority);
        return Task.FromResult(
            $"Приоритет слотов агента {session.Agent.Name} → {priority}");
    }
}

/// <summary>
/// Смена рабочей директории агента (cwd для shell/git-тулз). Директор может
/// перенаправить агента в нужную папку (проект, репозиторий), чтобы shell
/// работал там, а не в дефолтной папке хоста.
/// </summary>
public sealed class SetWorkDirTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SetWorkDirTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.SetWorkDir,
        Description =
            "Задать рабочую директорию агента (cwd для shell/git-тулз). " +
            "Используй, когда агент должен работать в конкретной папке проекта, " +
            "а не в дефолтной. Путь должен существовать.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"},"work_dir":{"type":"string","description":"Абсолютный путь к существующей директории"}},"required":["agent","work_dir"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(agentRef))
        {
            return Task.FromResult("Error: обязателен agent");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        var workDir = ToolArguments.GetString(document, "work_dir");
        try
        {
            _supervisor.SetWorkDir(session.Agent.Id, workDir ?? "");
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }

        return Task.FromResult(
            $"Рабочая директория агента {session.Agent.Name} → {session.WorkDir}");
    }
}

/// <summary>
/// Диагностика живого агента (паттерн subagent_status из QwenPlayground):
/// идёт ли ход, хвост последнего отчёта, токены, ошибки. Читает состояние
/// без побочных эффектов.
/// </summary>
public sealed class AgentStatusTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public AgentStatusTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.AgentStatus,
        Description = "Диагностика агента (по id или имени): состояние, идёт ли ход, " +
                      "последний отчёт, расход токенов, ошибки. Без побочных эффектов.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"}},"required":["agent"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(agentRef))
        {
            return Task.FromResult("Error: обязателен agent");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        var agent = session.Agent;
        var lines = new List<string>
        {
            $"Агент {agent.Name} ({agent.Id.Value})",
            $"- Состояние: {agent.State}{(session.Running ? " (ход идёт)" : "")}",
            $"- Профиль: {agent.ProfileId}, задача: {agent.CurrentTaskId ?? "—"}",
            $"- Приоритет слотов: {agent.SlotPriority}, сервер: {agent.ServerId ?? "любой"}",
            $"- Токены: prompt={session.PromptTokens}, completion={session.CompletionTokens}",
            $"- Сообщений в истории: {session.ConversationSnapshot().Count}",
        };

        lines.Add(session.LastReport is { } report
            ? $"- Последний отчёт: {Truncate(report, 300)}"
            : "- Последний отчёт: (нет)");

        lines.Add(session.LastError is not null
            ? $"- ОШИБКА: {Truncate(session.LastError, 300)}"
            : "- Ошибок нет");

        return Task.FromResult(string.Join("\n", lines));
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// Прочитать последние сообщения агента (паттерн subagent_read): процесс работы,
/// а не только финальный отчёт. Читает историю сессии без побочных эффектов.
/// </summary>
public sealed class ReadAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public ReadAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.ReadAgent,
        Description = "Прочитать последние N сообщений агента (по id или имени): " +
                      "что он делал, какие тулзы вызывал. По умолчанию 5.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"},"last":{"type":"integer","description":"Сколько последних сообщений (по умолчанию 5)"}},"required":["agent"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        if (string.IsNullOrWhiteSpace(agentRef))
        {
            return Task.FromResult("Error: обязателен agent");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        var last = ToolArguments.GetInt(document, "last");
        if (last <= 0)
        {
            last = 5;
        }

        // Снимок под ConversationGate (волна 2, P1-3): перечисление живого
        // списка падает на конкурентной мутации AgentLoop.
        var messages = session.ConversationSnapshot();
        if (messages.Count == 0)
        {
            return Task.FromResult($"Агент {session.Agent.Name}: история пуста.");
        }

        var start = Math.Max(0, messages.Count - last);
        var lines = new List<string>
        {
            $"Агент {session.Agent.Name} — последние {Math.Min(last, messages.Count)} из {messages.Count} сообщений:",
            "",
        };
        for (var i = start; i < messages.Count; i++)
        {
            var message = messages[i];
            lines.Add($"--- [{i + 1}] {message.Role} ---");
            lines.Add(Truncate(message.Content, 500));
            if (message.ToolCalls.Count > 0)
            {
                lines.Add($"[тулзы: {string.Join(", ", message.ToolCalls.Select(call => call.Name))}]");
            }

            lines.Add("");
        }

        return Task.FromResult(string.Join("\n", lines));
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// Синхронное делегирование задачи новому агенту (паттерн spawn_subagent из
/// QwenPlayground, DESIGN §4.2): спавн агента → задача в inbox → ход до
/// терминала → отчёт как ответ тула; ход директора блокируется до отчёта
/// делегата, не втягивая работу в свой контекст. Позиция по таймаутам: у
/// делегированного хода нет отдельного дедлайна — его ограничивают
/// MaxIterations профиля, idle-таймаут LLM-стрима (120с молчания —
/// OpenAiLlmClient) и отмена, распространяющаяся от токена директора
/// (отмена хода директора отменяет и ход делегата). «Медленный, но живой»
/// стрим может держать директора долго — осознанно: делегированная работа
/// не ограничена по времени.
/// </summary>
public sealed class DelegateTaskTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public DelegateTaskTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.DelegateTask,
        Description = "Синхронно делегировать задачу новому агенту: спавн по профилю, " +
                      "выполнение до отчёта, возврат отчёта как результата. Для работы, " +
                      "которую не стоит тянуть в свой контекст (исследование, файловая " +
                      "работа). Задача формулируется полностью — агент не видит ваш контекст.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"task":{"type":"string","description":"Полная формулировка задачи: цель, контекст, ограничения, что считается результатом"},"profile":{"type":"string","description":"Профиль агента (по умолчанию worker)"},"name":{"type":"string","description":"Имя агента"},"slot_priority":{"type":"integer","description":"Приоритет на серверные слоты"}},"required":["task"]}""",
    };

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var task = ToolArguments.GetString(document, "task");
        if (string.IsNullOrWhiteSpace(task))
        {
            return "Error: обязателен task — полная формулировка задачи";
        }

        var profile = ToolArguments.GetString(document, "profile") ?? DefaultProfiles.Worker;
        var name = ToolArguments.GetString(document, "name")
            ?? $"del-{DateTime.UtcNow:HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
        var slotPriority = ToolArguments.GetInt(document, "slot_priority");

        AgentId id;
        try
        {
            id = _supervisor.Spawn(profile, name, slotPriority: slotPriority, spawnedBy: context.AgentId);
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }

        // W3-4: wake:false — ход исполняется напрямую сразу ниже. Иначе wake-цикл
        // гонится с прямым ходом: проигравший гонку (Busy) убивает агента в
        // finally посреди обработки делегированной задачи.
        _supervisor.Send(id, task, context.Actor, wake: false);
        TurnOutcome outcome;
        string? report;
        try
        {
            // Синхронное делегирование: приоритет — результат тула, в inbox
            // директора не пушим (иначе двойная доставка). LastReport + событие
            // пишутся в любом случае (см. RouteFinalText.suppressPush).
            outcome = await _supervisor.RunTurnAsync(
                id, cancellationToken, suppressFinalTextRouting: true);
            // Отчёт читаем ДО убийства: после Kill сессия уже не найдётся.
            report = _supervisor.FindSession(id)?.LastReport ?? outcome.FinalText;
        }
        finally
        {
            // One-shot агент умирает после отчёта (DESIGN §4.2, волна 2, P3-15):
            // иначе сессии и каталоги data/agents/ копятся с каждой делегацией.
            // История остаётся на диске.
            await _supervisor.Kill(id);
        }

        if (outcome.Busy)
        {
            return "Error: агент unexpectedly занят (гонка спавна)";
        }

        var stats = $"Итераций: {outcome.Iterations}, тулзов: {outcome.ToolCalls}, " +
                    $"время: {outcome.Duration.TotalSeconds:F1}с";

        if (outcome.Error is not null)
        {
            return $"Агент {name} ({id.Value}) завершился с ошибкой: {outcome.Error}\n{stats}";
        }

        if (outcome.Canceled)
        {
            return $"Агент {name} ({id.Value}) отменён.\n{stats}";
        }

        return
            $"Агент {name} ({id.Value}) завершил работу.\n\n" +
            $"— Отчёт —\n{(string.IsNullOrWhiteSpace(report) ? "(пусто — см. чат агента)" : report)}\n\n" +
            $"{stats}";
    }
}

/// <summary>
/// Закрепить файл отчёта на панели рабочего пространства (WORKSPACE_V2).
/// Директор пинит файлы, которые важно держать на виду; человек — через UI.
/// </summary>
public sealed class PinFileTool : ITool
{
    private readonly PinnedFilesService _pinned;
    private readonly AgentSupervisor _supervisor;

    public PinFileTool(PinnedFilesService pinned, AgentSupervisor supervisor)
    {
        _pinned = pinned;
        _supervisor = supervisor;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.PinFile,
        Description = "Закрепить файл отчёта агента на панели рабочего пространства " +
                      "(список закреплённых файлов + ридер). Путь — относительный, " +
                      "внутри рабочей директории агента.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"},"path":{"type":"string","description":"Путь к файлу (относительно workdir агента)"}},"required":["agent","path"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        var path = ToolArguments.GetString(document, "path");
        if (string.IsNullOrWhiteSpace(agentRef) || string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult("Error: обязательны agent и path");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        var added = _pinned.Pin(session.Agent.Id.Value, path, context.Actor);
        return Task.FromResult(added
            ? $"Файл закреплён: {session.Agent.Name} → {path}"
            : $"Файл уже закреплён: {path}");
    }
}

/// <summary>Снять файл с панели закреплённых (WORKSPACE_V2).</summary>
public sealed class UnpinFileTool : ITool
{
    private readonly PinnedFilesService _pinned;
    private readonly AgentSupervisor _supervisor;

    public UnpinFileTool(PinnedFilesService pinned, AgentSupervisor supervisor)
    {
        _pinned = pinned;
        _supervisor = supervisor;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.UnpinFile,
        Description = "Убрать файл с панели закреплённых файлов рабочего пространства.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"agent":{"type":"string","description":"Id или имя агента"},"path":{"type":"string","description":"Путь к файлу"}},"required":["agent","path"]}""",
    };

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var agentRef = ToolArguments.GetString(document, "agent");
        var path = ToolArguments.GetString(document, "path");
        if (string.IsNullOrWhiteSpace(agentRef) || string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult("Error: обязательны agent и path");
        }

        var session = _supervisor.FindAgent(agentRef);
        if (session is null)
        {
            return Task.FromResult($"Error: агент '{agentRef}' не найден");
        }

        var removed = _pinned.Unpin(session.Agent.Id.Value, path);
        return Task.FromResult(removed
            ? $"Файл снят с панели: {path}"
            : $"Файл не был закреплён: {path}");
    }
}