using System.Text.Json;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Todo;

namespace Shoggoth.Core.Tools.Todo;

/// <summary>
/// TODO-план агента (AGENT_TODO.md, механика opencode todo_write): ЕДИНСТВЕННАЯ
/// тулза плана — принимает ВЕСЬ список каждый вызов (полное замещение предыдущего).
/// Инкрементальных operations (done/undone/remove по индексам, как TODO_manage
/// в QP) сознательно нет: индексная арифметика — грабли для локальных моделей
/// (QP вынужден был писать реконструкцию с фильтром), а полный список идемпотентен
/// и однозначен для UI.
///
/// Результат — нумерованный список QP-формата (TodoFormat.RenderList): якорь
/// актуального состояния для модели (следующий вызов пишет список заново —
/// модель видит, что именно записала). План виден модели через историю
/// (свой последний вызов + результат); реинжекций в промпт НЕТ (KV-кеш +
/// галлюцинации — решения владельца 2026-12-10).
/// </summary>
[Tool(
    ToolNames.TodoWrite,
    "Create or update the agent's TODO plan (the working plan for the current task). " +
    "The owner sees it in the TODO panel above the chat. Use proactively when the task " +
    "has 3 or more separate steps, or when the user gave several tasks. Send the ENTIRE " +
    "list on every call - it replaces the previous one. Mark an item in_progress when you " +
    "start it, and completed when it is really done. Call only when the list changed. " +
    "An empty array clears the list. " +
    "Statuses: pending | in_progress | completed.")]
public sealed class TodoWriteTool : ITool
{
    private readonly TodoService _todos;

    public TodoWriteTool(TodoService todos) => _todos = todos;

    public ToolDefinition Definition { get; } = ToolSchema.From<TodoWriteTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("The whole TODO list (replaces the previous one)", Required = true)]
        public List<TodoEntry> Todos { get; set; } = [];
    }

    /// <summary>Пункт TODO-плана для схемы (вложенная items); домен — Todo.TodoItem.</summary>
    public sealed class TodoEntry
    {
        [ToolParameter("Item text (one line)", Required = true)]
        public string Content { get; set; } = "";

        [ToolParameter("Item status (default pending)", Enum = new[] { "pending", "in_progress", "completed" })]
        public string Status { get; set; } = "";
    }

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("todos", out var todosElement))
        {
            return Task.FromResult(
                "Error: параметр todos обязателен — массив пунктов {content, status}. " +
                "Пустой массив очищает список.");
        }

        if (todosElement.ValueKind != JsonValueKind.Array)
        {
            return Task.FromResult("Error: todos должен быть массивом пунктов {content, status}.");
        }

        var items = new List<TodoItem>();
        foreach (var element in todosElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var content = element.TryGetProperty("content", out var contentElement)
                && contentElement.ValueKind == JsonValueKind.String
                    ? contentElement.GetString()?.Trim()
                    : null;
            if (string.IsNullOrWhiteSpace(content))
            {
                continue; // пустые пункты не живут (правило QP)
            }

            var status = TodoStatus.Pending;
            if (element.TryGetProperty("status", out var statusElement)
                && statusElement.ValueKind == JsonValueKind.String)
            {
                var raw = statusElement.GetString()?.Trim();
                if (!string.IsNullOrEmpty(raw) && !TryParseStatus(raw, out status))
                {
                    return Task.FromResult(
                        $"Error: неизвестный статус «{raw}». Допустимые: pending, in_progress, completed.");
                }
            }

            items.Add(new TodoItem { Content = content!, Status = status });
        }

        var list = _todos.Write(context.AgentId, items, TodoList.SourceAgent);
        return Task.FromResult(
            list.Items.Count == 0 ? "TODO: список очищен (0 пунктов)." : RenderList(list));
    }

    private static bool TryParseStatus(string raw, out TodoStatus status)
    {
        switch (raw.ToLowerInvariant())
        {
            case "pending":
                status = TodoStatus.Pending;
                return true;
            case "in_progress":
                status = TodoStatus.InProgress;
                return true;
            case "completed":
                status = TodoStatus.Completed;
                return true;
            default:
                status = TodoStatus.Pending;
                return false;
        }
    }

    /// <summary>
    /// Формат вывода QP (TodoFormat.RenderList): счётчик + нумерованные строки
    /// (маркеры opencode: [x] completed, [>] in_progress, [ ] pending) + all-done
    /// nag. Нумерация 1-based — для человека в панели; тулза-инкрементов нет,
    /// индексы моделью не используются.
    /// </summary>
    internal static string RenderList(TodoList list)
    {
        var done = list.DoneCount;
        var lines = new List<string> { $"TODO ({done}/{list.Items.Count} done):" };
        foreach (var (item, index) in list.Items.Select((item, index) => (item, index)))
        {
            var marker = item.Status switch
            {
                TodoStatus.Completed => "x",
                TodoStatus.InProgress => ">",
                _ => " ",
            };
            lines.Add($"{index + 1}. [{marker}] {item.Content}");
        }

        if (list.Items.Count > 0 && done == list.Items.Count)
        {
            lines.Add("✅ Все цели выполнены. Если работа закончена — отчитайся владельцу " +
                      "и очисти список (todo_write с пустым массивом или кнопка «очистить» в панели TODO).");
        }

        return string.Join("\n", lines);
    }
}