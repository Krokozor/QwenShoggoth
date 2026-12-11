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
public sealed class TodoWriteTool : ITool
{
    private readonly TodoService _todos;

    public TodoWriteTool(TodoService todos) => _todos = todos;

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.TodoWrite,
        Description =
            "Создать или обновить TODO-план агента (рабочий план по текущей задаче). " +
            "Владелец видит его в панели TODO над чатом. Используй проактивно, когда в задаче " +
            "3 и более отдельных шага, или когда пользователь дал несколько задач. Отправляй ВЕСЬ " +
            "список при каждом вызове — он замещает предыдущий. Помечай пункт in_progress, " +
            "когда начал его, и completed, когда он реально сделан. Вызывай только когда " +
            "список изменился. Пустой массив очищает список. " +
            "Статусы: pending | in_progress | completed.",
        ParametersJsonSchema =
            """{"type":"object","properties":{"todos":{"type":"array","items":{"type":"object","properties":{"content":{"type":"string","description":"Текст пункта (одна строка)"},"status":{"type":"string","enum":["pending","in_progress","completed"],"description":"Статус пункта (по умолчанию pending)"}},"required":["content"]},"description":"Весь TODO-список (замещает предыдущий)"},"required":["todos"]}}""",
    };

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