using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Tools.Management;

/// <summary>
/// Тулзы канбана V2 (KANBAN_V2.md): тонкие адаптеры над
/// <see cref="V2KanbanService"/>. Объявление — по конвенции TOOL_EXPANSION
/// волна R: [Tool] + вложенный Args + ToolSchema.From/ToolBinding.Bind.
/// Описания — на английском, семантика статусов живёт в описаниях, а не в
/// запретах кода. Регистрируются рядом с V1; V1-тулзы пока не запрещаются.
/// </summary>
public static class V2ManagementTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry,
        V2KanbanService kanban,
        AgentSupervisor? supervisor = null,
        Func<AgentId, string, bool>? setProjectWorkDir = null)
    {
        registry.Register(new CreateTaskV2Tool(kanban));
        registry.Register(new ListTasksV2Tool(kanban));
        registry.Register(new MoveTaskV2Tool(kanban));
        registry.Register(new AssignTaskV2Tool(kanban, supervisor));
        registry.Register(new TaskHistoryV2Tool(kanban));
        registry.Register(new MyTaskV2Tool(kanban));
        registry.Register(new TaskTodoV2Tool(kanban));
        registry.Register(new SetProjectWorkDirTool(setProjectWorkDir));
    }

    internal static string DisplayId(int id) => $"T-{id}";

    internal static bool TryParseStatus(string? text, out CardStatus status)
    {
        status = CardStatus.Backlog;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case "backlog": status = CardStatus.Backlog; return true;
            case "in_progress": status = CardStatus.InProgress; return true;
            case "review": status = CardStatus.Review; return true;
            case "done": status = CardStatus.Done; return true;
            case "cancelled": status = CardStatus.Cancelled; return true;
            default: return false;
        }
    }

    internal static string StatusName(CardStatus status) => status switch
    {
        CardStatus.Backlog => "backlog",
        CardStatus.InProgress => "in_progress",
        CardStatus.Review => "review",
        CardStatus.Done => "done",
        CardStatus.Cancelled => "cancelled",
        _ => status.ToString(),
    };

    internal static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : text.Trim().Split('\n')[0];

    /// <summary>
    /// Полный контракт карточки: всё, что нужно исполнителю — айди, статус,
    /// описание, todo, вложения и путь к папке карточки (куда класть файлы).
    /// Используется и в my_task (дефолт), и в выдаче в чат при назначении.
    /// </summary>
    internal static string BuildCardContract(V2KanbanService kanban, int cardId)
    {
        var card = kanban.Find(cardId);
        if (card is null)
        {
            return $"Task {DisplayId(cardId)} not found.";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{DisplayId(card.Id)} [{StatusName(card.Status)}] {card.Title ?? FirstLine(kanban.ReadActiveDescription(card.Id))}");
        sb.AppendLine($"Card id: {card.Id}");
        sb.AppendLine($"Status: {StatusName(card.Status)}");
        sb.AppendLine($"Assignee: {kanban.AssigneeOf(card.Id) ?? "—"}");

        if (kanban.ReadActiveDescription(card.Id) is { } description)
        {
            sb.AppendLine($"Description:\n{description}");
        }

        var todo = kanban.ListTodo(card.Id);
        if (todo.Count > 0)
        {
            sb.AppendLine("Todo:");
            foreach (var item in todo)
            {
                sb.AppendLine($"  [{(item.Done ? "x" : " ")}] {item.Id}: {item.Text}");
            }
        }

        var attachments = kanban.ListAttachments(card.Id);
        if (attachments.Count > 0)
        {
            sb.AppendLine($"Attachments: {string.Join(", ", attachments.Select(a => a.Name))}");
        }

        var folder = kanban.CardFolderPath(card.Id);
        sb.AppendLine($"Card folder: {folder}");
        sb.AppendLine($"(put files you want attached to this card into {Path.Combine(folder, "attachments")})");

        return sb.ToString().TrimEnd();
    }
}

[Tool(ToolNames.CreateTask,
    "Create a V2 task. The description is the contract with the executor: state " +
    "the goal, context, what to do and acceptance criteria inside it. Title is " +
    "optional (derived from the description's first line if omitted). Statuses: " +
    "backlog (to do), in_progress (being done), review (ready for acceptance), " +
    "done (accepted), cancelled (no longer needed, keep the reason).")]
public sealed class CreateTaskV2Tool(V2KanbanService kanban) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Task text: goal, context, what to do, acceptance criteria.", Required = true)]
        public string Description { get; set; } = string.Empty;

        [ToolParameter("Optional short title; omitted - first line of the description.")]
        public string? Title { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<CreateTaskV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);
            if (string.IsNullOrWhiteSpace(args.Description))
            {
                return Task.FromResult("Error: description is required - it is the contract with the executor");
            }

            var card = kanban.Create(args.Description, context.Actor, args.Title);
            var label = card.Title ?? args.Description.Trim().Split('\n')[0];
            return Task.FromResult($"Task {V2ManagementTools.DisplayId(card.Id)} created in backlog: {label}");
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }
}

[Tool(ToolNames.ListTasks,
    "List V2 tasks (oldest first) or get one task in detail with task_id: status, " +
    "assignee, active description and attachments.")]
public sealed class ListTasksV2Tool(V2KanbanService kanban) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Filter: backlog/in_progress/review/done/cancelled.")]
        public string? Status { get; set; }

        [ToolParameter("Details of a single task (id as a number, e.g. 42 for T-42).")]
        public int? TaskId { get; set; }

        [ToolParameter("Include tombstone (deleted) cards.")]
        public bool IncludeDeleted { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<ListTasksV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);
            if (args.TaskId is { } id)
            {
                return Task.FromResult(Detail(id, args.IncludeDeleted));
            }

            CardStatus? status = null;
            if (!string.IsNullOrWhiteSpace(args.Status))
            {
                if (!V2ManagementTools.TryParseStatus(args.Status, out var parsed))
                {
                    return Task.FromResult(
                        $"Error: unknown status '{args.Status}' (valid: backlog, in_progress, review, done, cancelled)");
                }

                status = parsed;
            }

            var cards = kanban.List(args.IncludeDeleted)
                .Where(card => status is null || card.Status == status).ToList();
            if (cards.Count == 0)
            {
                return Task.FromResult("No tasks.");
            }

            // Одно чтение assignments.json на весь список вместо AssigneeOf на карточку.
            var assigneeMap = kanban.AssigneeMap();
            var lines = cards.Select(card =>
            {
                var label = card.Title ?? FirstLine(kanban.ReadActiveDescription(card.Id));
                var line = $"{V2ManagementTools.DisplayId(card.Id)} [{V2ManagementTools.StatusName(card.Status)}] {label}";
                if (card.IsDeleted)
                {
                    line += " (deleted)";
                }
                else if (assigneeMap.TryGetValue(card.Id, out var assignee))
                {
                    line += $" (assignee: {assignee})";
                }

                return line;
            });
            return Task.FromResult(string.Join("\n", lines));
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }

    private string Detail(int id, bool includeDeleted)
    {
        var lookup = kanban.Lookup(id);
        switch (lookup)
        {
            case V2CardLookup.Missing:
                return $"Error: task {V2ManagementTools.DisplayId(id)} not found";
            case V2CardLookup.Damaged:
                return $"Error: task {V2ManagementTools.DisplayId(id)} is damaged (card.json unreadable)";
            case V2CardLookup.Deleted:
                if (!includeDeleted)
                {
                    return $"Error: task {V2ManagementTools.DisplayId(id)} was deleted";
                }

                break;
        }

        var card = kanban.Find(id)!;
        var text = new StringBuilder()
            .AppendLine($"{V2ManagementTools.DisplayId(card.Id)} [{V2ManagementTools.StatusName(card.Status)}] " +
                        $"{card.Title ?? FirstLine(kanban.ReadActiveDescription(card.Id))}")
            .AppendLine($"Created by: {card.CreatedBy}, revision: {card.Revision}")
            .AppendLine($"Assignee: {kanban.AssigneeOf(card.Id) ?? "—"}");
        if (card.IsDeleted)
        {
            text.AppendLine($"Deleted by: {card.DeletedBy} at {card.DeletedAt:dd.MM HH:mm}");
        }

        if (kanban.ReadActiveDescription(id) is { } description)
        {
            text.AppendLine($"Description:\n{description}");
        }

        var attachments = kanban.ListAttachments(id);
        if (attachments.Count > 0)
        {
            text.AppendLine($"Attachments: {string.Join(", ", attachments.Select(a => a.Name))}");
        }

        return text.ToString().TrimEnd();
    }

    private static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : text.Trim().Split('\n')[0];
}

[Tool(ToolNames.MoveTask,
    "Move a V2 task between statuses. Statuses: backlog (to do), in_progress " +
    "(being done), review (ready for acceptance - show the result), done " +
    "(accepted by the human/director), cancelled (no longer needed, with a " +
    "reason). Moving to done from anywhere but review is allowed but warned " +
    "about - acceptance is skipped. Always pass a short reason: it goes into " +
    "the card journal.")]
public sealed class MoveTaskV2Tool(V2KanbanService kanban) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Task id as a number (e.g. 42 for T-42).", Required = true)]
        public int TaskId { get; set; }

        [ToolParameter("New status: backlog/in_progress/review/done/cancelled.", Required = true)]
        public string Status { get; set; } = string.Empty;

        [ToolParameter("Short reason for the move (one sentence) - goes into the card journal.")]
        public string? Reason { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<MoveTaskV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);
            if (!V2ManagementTools.TryParseStatus(args.Status, out var status))
            {
                return Task.FromResult(
                    $"Error: unknown status '{args.Status}' (valid: backlog, in_progress, review, done, cancelled)");
            }

            var result = kanban.Move(args.TaskId, status, context.Actor, args.Reason);
            var message = $"Task {V2ManagementTools.DisplayId(args.TaskId)} → {V2ManagementTools.StatusName(status)}";
            if (result.Warning is { } warning)
            {
                message += $"\n⚠ {warning}";
            }

            return Task.FromResult(message);
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }
}

[Tool(ToolNames.AssignTask,
    "Assign a V2 task to an agent by id or name. Omit agent to unassign. " +
    "Assignment is tracked by the board manager, not on the card.")]
public sealed class AssignTaskV2Tool(V2KanbanService kanban, AgentSupervisor? supervisor) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Task id as a number.", Required = true)]
        public int TaskId { get; set; }

        [ToolParameter("Agent id or name; omit to unassign.")]
        public string? Agent { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<AssignTaskV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);
            if (string.IsNullOrWhiteSpace(args.Agent))
            {
                kanban.Assign(args.TaskId, null, context.Actor);
                return Task.FromResult($"Task {V2ManagementTools.DisplayId(args.TaskId)} unassigned.");
            }

            if (supervisor is null)
            {
                return Task.FromResult("Error: agent resolution is unavailable in this context");
            }

            var session = supervisor.FindAgent(args.Agent);
            if (session is null)
            {
                return Task.FromResult($"Error: agent '{args.Agent}' not found");
            }

            // Плохие назначения — предупреждение, не блокировка (KANBAN_V2.md §3):
            // директору не держать руки, но и молчать не надо.
            var card = kanban.Find(args.TaskId);
            var warning = card is { Status: CardStatus.Done or CardStatus.Cancelled }
                ? $"\n⚠ Task is {V2ManagementTools.StatusName(card.Status)} — the work is closed; " +
                  "the assignment is recorded but likely meaningless."
                : null;

            kanban.Assign(args.TaskId, session.Agent.Id.Value, context.Actor);

            // Выдача полного контракта в чат при каждом назначении (решение
            // владельца 2026-12-22): агент сразу знает, что ему дали, и с
            // первого хода корректно планирует. Не «напоминание почитать
            // тулзу» — тот лишний ход тратился бы зря.
            var contract = V2ManagementTools.BuildCardContract(kanban, args.TaskId);
            try
            {
                supervisor.Send(session.Agent.Id, contract, context.Actor, wake: true);
            }
            catch (Exception ex)
            {
                // Назначение уже записано; сбой доставки — не причина ронять тулзу.
                Console.Error.WriteLine(
                    $"[kanban] не удалось отправить контракт агенту {session.Agent.Id.Value}: {ex.Message}");
            }

            return Task.FromResult(
                $"Task {V2ManagementTools.DisplayId(args.TaskId)} assigned to {session.Agent.Name} ({session.Agent.Id.Value}){warning}");
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }
}

[Tool(ToolNames.TaskHistory,
    "Journal of a V2 card: creation, moves with reasons, assignments, " +
    "deletions. Newest entries first.")]
public sealed class TaskHistoryV2Tool(V2KanbanService kanban) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Task id as a number.", Required = true)]
        public int TaskId { get; set; }

        [ToolParameter("How many recent entries (default 10).")]
        public int Last { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<TaskHistoryV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);
            var last = args.Last <= 0 ? 10 : args.Last;
            var entries = kanban.ReadJournal(args.TaskId);
            if (entries.Count == 0)
            {
                return Task.FromResult($"Task {V2ManagementTools.DisplayId(args.TaskId)}: journal is empty.");
            }

            var lines = entries
                .OrderByDescending(entry => entry.Seq)
                .Take(last)
                .Select(entry =>
                {
                    var line = $"{entry.Timestamp:dd.MM HH:mm} · {Summarize(entry)} ({entry.Actor})";
                    return string.IsNullOrWhiteSpace(entry.Reason)
                        ? line
                        : $"{line} — «{entry.Reason}»";
                });
            return Task.FromResult(string.Join("\n", lines));
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }

    private static string Summarize(JournalEntry entry) => entry.Type switch
    {
        "card.created" => "Created",
        "status_changed" => $"{entry.From} → {entry.To}",
        "assigned" => $"Assigned to {entry.Agent}",
        "unassigned" => "Unassigned",
        "description_version_created" => $"Description version {entry.Version} created",
        "description_version_selected" => $"Active description: {entry.Version}",
        "title_changed" => $"Title: {entry.From ?? "—"} → {entry.To ?? "—"}",
        "attachment_added" => $"Attachment added: {entry.File}",
        "attachment_removed" => $"Attachment removed: {entry.File}",
        "todo_item_added" => "Todo item added",
        "todo_item_closed" => "Todo item closed",
        "card.deleted" => "Deleted",
        _ => entry.Type,
    };
}

[Tool(ToolNames.MyTask,
    "Get your assigned V2 kanban card and everything about it: id, status, " +
    "description, todo, attachments and the card folder path (where to put " +
    "files). By default returns the card assigned to you. Pass card_id to " +
    "query a specific card, part to get a single piece (description/todo/" +
    "journal/attachments), or all=true to list every card on the board.")]
public sealed class MyTaskV2Tool(V2KanbanService kanban) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Specific card id. Omit for the card assigned to you.")]
        public int? CardId { get; set; }

        [ToolParameter("Which piece to return: all (default), description, todo, journal, attachments.")]
        public string? Part { get; set; }

        [ToolParameter("List every card on the board instead of a single card.")]
        public bool All { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<MyTaskV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);

            if (args.All)
            {
                return Task.FromResult(ListAll());
            }

            var cardId = args.CardId ?? kanban.CardIdForAgent(context.AgentId.Value);
            if (cardId is null)
            {
                return Task.FromResult("No card is assigned to you.");
            }

            return Task.FromResult(RenderCard(cardId.Value, args.Part));
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }

    private string ListAll()
    {
        var cards = kanban.List();
        if (cards.Count == 0)
        {
            return "No tasks on the board.";
        }

        var assigneeMap = kanban.AssigneeMap();
        var lines = cards.Select(card =>
        {
            var label = card.Title ?? V2ManagementTools.FirstLine(kanban.ReadActiveDescription(card.Id));
            var line = $"{V2ManagementTools.DisplayId(card.Id)} [{V2ManagementTools.StatusName(card.Status)}] {label}";
            if (assigneeMap.TryGetValue(card.Id, out var assignee))
            {
                line += $" (assignee: {assignee})";
            }

            return line;
        });
        return string.Join("\n", lines);
    }

    private string RenderCard(int cardId, string? part)
    {
        var piece = string.IsNullOrWhiteSpace(part) ? "all" : part.Trim().ToLowerInvariant();
        return piece switch
        {
            "all" => V2ManagementTools.BuildCardContract(kanban, cardId),
            "description" => kanban.ReadActiveDescription(cardId) ?? "(no description)",
            "todo" => RenderTodo(cardId),
            "journal" => RenderJournal(cardId),
            "attachments" => RenderAttachments(cardId),
            _ => $"Error: unknown part '{part}' (valid: all, description, todo, journal, attachments)",
        };
    }

    private string RenderTodo(int cardId)
    {
        var todo = kanban.ListTodo(cardId);
        if (todo.Count == 0)
        {
            return "Todo is empty.";
        }

        return string.Join("\n", todo.Select(item =>
            $"  [{(item.Done ? "x" : " ")}] {item.Id}: {item.Text}" +
            (item.Done && item.DoneBy is { } by ? $" (closed by {by})" : "")));
    }

    private string RenderJournal(int cardId)
    {
        var entries = kanban.ReadJournal(cardId);
        if (entries.Count == 0)
        {
            return "Journal is empty.";
        }

        return string.Join("\n", entries
            .OrderByDescending(e => e.Seq)
            .Take(15)
            .Select(e => $"{e.Timestamp:dd.MM HH:mm} · {e.Type} ({e.Actor})" +
                         (string.IsNullOrWhiteSpace(e.Reason) ? "" : $" — «{e.Reason}»")));
    }

    private string RenderAttachments(int cardId)
    {
        var attachments = kanban.ListAttachments(cardId);
        if (attachments.Count == 0)
        {
            return "No attachments.";
        }

        var folder = Path.Combine(kanban.CardFolderPath(cardId), "attachments");
        return string.Join("\n", attachments.Select(a => $"  {a.Name} ({a.Size} bytes)") ) +
               $"\nFolder: {folder}";
    }
}

[Tool(ToolNames.TaskTodo,
    "Manage the todo list of a V2 kanban card — the shared working memory of " +
    "everyone working on it. action=add creates an item (text required); " +
    "action=close marks an item done (item_id required). By default operates " +
    "on the card assigned to you; pass card_id for another card.")]
public sealed class TaskTodoV2Tool(V2KanbanService kanban) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Action: add or close.", Required = true)]
        public string Action { get; set; } = string.Empty;

        [ToolParameter("Card id. Omit for the card assigned to you.")]
        public int? CardId { get; set; }

        [ToolParameter("Item text (required for add).")]
        public string? Text { get; set; }

        [ToolParameter("Item id to close (required for close), e.g. t1.")]
        public string? ItemId { get; set; }
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<TaskTodoV2Tool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);

            var cardId = args.CardId ?? kanban.CardIdForAgent(context.AgentId.Value);
            if (cardId is null)
            {
                return Task.FromResult("Error: no card is assigned to you and no card_id given");
            }

            switch (args.Action.Trim().ToLowerInvariant())
            {
                case "add":
                    var item = kanban.AddTodoItem(cardId.Value, args.Text ?? "", context.Actor);
                    return Task.FromResult($"Todo {item.Id} added to {V2ManagementTools.DisplayId(cardId.Value)}: {item.Text}");
                case "close":
                    if (string.IsNullOrWhiteSpace(args.ItemId))
                    {
                        return Task.FromResult("Error: item_id is required for close");
                    }

                    var closed = kanban.CloseTodoItem(cardId.Value, args.ItemId.Trim(), context.Actor);
                    return Task.FromResult($"Todo {closed.Id} closed on {V2ManagementTools.DisplayId(cardId.Value)}: {closed.Text}");
                default:
                    return Task.FromResult($"Error: unknown action '{args.Action}' (valid: add, close)");
            }
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }
}

/// <summary>
/// Задать корень проекта (PROJECTS.md «Рабочая папка»): папка, где команда
/// «херачит». Директор указывает её один раз — все агенты проекта используют её
/// как рабочую директорию (#123: per-agent WorkDir убрана, смена действует
/// немедленно). Путь должен существовать (тулза папки не создаёт). Пустая строка
/// снимает папку. Резолвит проект агента через late-bound реестр, единственный
/// писатель — ProjectRegistry.SetWorkDir. Только директор.
/// </summary>
[Tool(ToolNames.SetProjectWorkDir,
    "Set the project's root folder — where the team works. The folder must already " +
    "exist (this tool does not create it). Every agent of the project uses it as its " +
    "working directory: relative paths and shell resolve from it, and the change takes " +
    "effect immediately (no wait for the next turn). Pass an empty string to clear the " +
    "project folder. Director-only. Use when the project's code lives in a specific " +
    "folder and the team should work there.")]
public sealed class SetProjectWorkDirTool(Func<AgentId, string, bool>? setProjectWorkDir) : ITool
{
    public sealed class Args
    {
        [ToolParameter("Absolute path of the project folder (must exist). Empty string clears it.", Required = true)]
        public string Path { get; set; } = string.Empty;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<SetProjectWorkDirTool>();

    public Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        // #123: движение корнем проекта — стратегическая операция, только директор.
        if (context.Profile?.EffectiveRole != AgentRole.Director)
        {
            return Task.FromResult("Error: only the director can change the project root.");
        }

        if (setProjectWorkDir is null)
        {
            return Task.FromResult("Error: project folder is not available in this context.");
        }

        try
        {
            using var document = ToolArguments.Parse(argumentsJson);
            var args = ToolBinding.Bind<Args>(document);
            var path = args.Path ?? string.Empty;

            // No-op: корень уже этот — ничего не меняем и честно говорим модели
            // «мы уже тут». Директор мог залупиться и поставить ту же папку —
            // модель не должна думать, что что-то сдвинулось. Сравнение от
            // нормализованных путей (как в ProjectRegistry.SetWorkDir).
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var normalized = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim());
            var currentRoot = context.WorkDir;
            var normalizedCurrent = string.IsNullOrWhiteSpace(currentRoot) ? null : Path.GetFullPath(currentRoot);
            if (string.Equals(normalized, normalizedCurrent, comparison))
            {
                return Task.FromResult(normalized is null
                    ? "Project folder is already cleared — nothing to do."
                    : $"Project root is already set to: {normalized} — nothing changed, we're already here.");
            }

            if (!setProjectWorkDir(context.AgentId, path))
            {
                return Task.FromResult("Error: project not found for this agent.");
            }

            return Task.FromResult(string.IsNullOrWhiteSpace(path)
                ? "Project folder cleared — agents no longer have a working directory; " +
                  "relative paths will fail until a new root is set."
                : $"Project root folder set to: {path}. All project agents use it as their " +
                  "working directory immediately — relative paths and shell resolve from it " +
                  "(no wait for the next turn).");
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }
}
