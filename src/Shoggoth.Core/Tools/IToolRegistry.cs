using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Tools;

/// <summary>
/// Реестр тулз (DESIGN.md §16.6): имя → инструмент. Дубликат имени — ошибка
/// регистрации (не тихий last-wins). Исполнение: неизвестная тулза → текст ошибки;
/// исключение → "Error: ..." текст (агент может восстановиться); отмена — наверх.
/// </summary>
public interface IToolRegistry
{
    IReadOnlyList<ToolDefinition> Definitions { get; }

    Task<string> ExecuteAsync(
        string name,
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>Реестр в памяти (встроенные тулзы + тестовые фейки).</summary>
public sealed class InMemoryToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ITool tool)
    {
        if (!_tools.TryAdd(tool.Definition.Name, tool))
        {
            throw new InvalidOperationException(
                $"duplicate tool name '{tool.Definition.Name}': уже зарегистрирован");
        }
    }

    public IReadOnlyList<ToolDefinition> Definitions =>
        _tools.Values.Select(tool => tool.Definition).ToList();

    public async Task<string> ExecuteAsync(
        string name,
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (!_tools.TryGetValue(name, out var tool))
        {
            return $"Error: unknown tool '{name}'";
        }

        try
        {
            return await tool.ExecuteAsync(argumentsJson, context, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Отмена хода — не ошибка тулзы: пробрасываем наверх (§16.6).
            throw;
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }
}