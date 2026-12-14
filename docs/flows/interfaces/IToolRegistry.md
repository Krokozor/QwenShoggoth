# IToolRegistry · Tools

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/15) · QwenShoggoth `main`

Предоставляет определения инструментов и находит обработчик по имени. Проверьте доступность инструмента для конкретного агента.

Объявление в `src/Shoggoth.Core/Tools/IToolRegistry.cs:13-43`

## Контракт

```csharp
IReadOnlyList<ToolDefinition> Definitions { get; }
ConcurrentDictionary<string, int> OrderOverrides { get; set; }
void Register(ITool tool)
bool TryRegister(ITool tool)
int UnregisterWhere(Func<ITool, bool> predicate)
Task<string> ExecuteAsync(string name, string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `InMemoryToolRegistry` · `src/Shoggoth.Core/Tools/IToolRegistry.cs:46`

## Связанные сценарии

- [Запуск и смена проекта](../flows/project.md)
- [Генерация и выполнение инструментов](../flows/agent-loop.md)
- [Внешние инструменты через MCP](../flows/mcp.md)
