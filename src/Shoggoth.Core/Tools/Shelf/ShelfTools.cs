using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Tools.Shelf;

/// <summary>
/// Управление полками инструментов (TOOL_SHELVES §3.5, порт QP ShelfTools):
/// активация добавляет тулзы группы в промпт НЕМЕДЛЕННО (mid-turn refresh —
/// цикл подменяет части промпта на следующей итерации, §3.6 «активация
/// немедленная»; модель продолжает работу в том же ходе), деактивация staged
/// (тулзы уходят при ближайшей естественной смене промпта: компакция/смена
/// сервера/рестарт). Состояние — AgentSession.ActiveShelves/PendingShelves
/// (state.json, write-through). Ответ содержит список тулз группы (QP-паттерн:
/// агент не знает, что изменилось в промпте, иначе).
/// </summary>
public static class ShelfTools
{
    public static void RegisterAll(InMemoryToolRegistry registry, AgentSupervisor supervisor)
    {
        registry.Register(new ActivateShelfTool(supervisor, registry));
        registry.Register(new DeactivateShelfTool(supervisor, registry));
    }
}

[Tool(ToolNames.ActivateShelf,
    "Activate a tool shelf (group): its tools join your prompt immediately and are " +
    "callable right away — keep working, do not wait for another turn. " +
    "Shelves are ability sets kept hidden until needed; deactivate with deactivate_shelf " +
    "when the ability is no longer needed.")]
public sealed class ActivateShelfTool : ITool
{
    /// <summary>Параметры вызова.</summary>
    public sealed class Args
    {
        [ToolParameter("Shelf name (case-insensitive)", Required = true)]
        public string Group { get; set; } = string.Empty;
    }

    private readonly AgentSupervisor _supervisor;
    private readonly IToolRegistry _registry;

    public ActivateShelfTool(AgentSupervisor supervisor, IToolRegistry registry)
    {
        _supervisor = supervisor;
        _registry = registry;

        // Описание дополняется каталогом полок (единый источник — ShelfCatalog;
        // статический текст атрибута устарел бы при добавлении полки).
        var schema = ToolSchema.From<ActivateShelfTool>();
        Definition = schema with
        {
            Description = schema.Description + " Available shelves: " + ShelfCatalog.RenderAvailable(),
        };
    }

    public ToolDefinition Definition { get; }

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);

        if (!ShelfCatalog.TryParse(args.Group, out var shelf))
        {
            return Task.FromResult(
                $"Error: неизвестная полка '{args.Group}'. Доступные: {ShelfCatalog.RenderAvailable()}");
        }

        var result = _supervisor.ActivateShelf(context.AgentId, shelf);
        if (result is null)
        {
            return Task.FromResult("Error: сессия агента не найдена");
        }

        var tools = GroupToolNames(_registry, shelf, context.Profile);
        return Task.FromResult(result switch
        {
            ShelfResult.AlreadyActive =>
                $"Полка '{shelf}' уже активна. Её тулзы в промпте: {tools}.",
            ShelfResult.Reactivated =>
                $"Полка '{shelf}' пере-активирована — отложенная деактивация отменена. " +
                $"Тулзы остаются в промпте: {tools}. Изменений промпта нет.",
            _ =>
                $"Полка '{shelf}' активирована — тулзы сразу в промпте, доступны с текущего хода: {tools}.",
        });
    }

    /// <summary>
    /// Имена тулз группы для ответа активации/деактивации. Профиль фильтрует
    /// список по <see cref="ToolPolicy"/> (issue #135): ответ не обещает тулзы,
    /// исполнение которых профиль запретит. Null-профиль (тесты) — без фильтра.
    /// </summary>
    internal static string GroupToolNames(IToolRegistry registry, ToolGroup group, Agents.AgentProfile? profile = null)
    {
        var names = registry.Definitions
            .Where(definition => definition.Group == group
                && (profile is null || ToolPolicy.IsRegistryAllowed(profile, definition.Name)))
            .Select(definition => definition.Name)
            .ToList();
        return names.Count == 0
            ? "(для этой полки пока нет тулз)"
            : string.Join(", ", names.Order(StringComparer.Ordinal));
    }
}

[Tool(ToolNames.DeactivateShelf,
    "Deactivate a tool shelf (group): its tools leave the prompt at the next natural " +
    "prompt change (compaction/server switch/restart), not immediately - this preserves " +
    "the KV cache. Until then the tools stay available. Use when the ability is no " +
    "longer needed; activate_shelf cancels the deactivation.")]
public sealed class DeactivateShelfTool : ITool
{
    /// <summary>Параметры вызова.</summary>
    public sealed class Args
    {
        [ToolParameter("Shelf name (case-insensitive)", Required = true)]
        public string Group { get; set; } = string.Empty;
    }

    private readonly AgentSupervisor _supervisor;
    private readonly IToolRegistry _registry;

    public DeactivateShelfTool(AgentSupervisor supervisor, IToolRegistry registry)
    {
        _supervisor = supervisor;
        _registry = registry;

        var schema = ToolSchema.From<DeactivateShelfTool>();
        Definition = schema with
        {
            Description = schema.Description + " Available shelves: " + ShelfCatalog.RenderAvailable(),
        };
    }

    public ToolDefinition Definition { get; }

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);

        if (!ShelfCatalog.TryParse(args.Group, out var shelf))
        {
            return Task.FromResult(
                $"Error: неизвестная полка '{args.Group}'. Доступные: {ShelfCatalog.RenderAvailable()}");
        }

        var result = _supervisor.DeactivateShelf(context.AgentId, shelf);
        if (result is null)
        {
            return Task.FromResult("Error: сессия агента не найдена");
        }

        if (result == ShelfResult.NotActive)
        {
            return Task.FromResult($"Полка '{shelf}' не активна.");
        }

        var tools = ActivateShelfTool.GroupToolNames(_registry, shelf, context.Profile);
        return Task.FromResult(
            $"Полка '{shelf}' помечена на деактивацию — тулзы выйдут из промпта при ближайшей " +
            $"естественной смене промпта (компакция/смена сервера/рестарт). До тех пор тулзы " +
            $"остаются доступны: {tools}. Сейчас промпт не меняется (KV-кеш сохранён). " +
            $"Пере-активация отменит деактивацию.");
    }
}