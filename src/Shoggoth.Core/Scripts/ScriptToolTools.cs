using System.Reflection;
using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Bundles;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Маркер скриптово-сгенерированной тулзы (SCRIPT_BUNDLES волна 2): type-aware
/// очистка через <see cref="IToolRegistry.UnregisterWhere"/> (прецедент MCP,
/// §21.3) — генерируемые тулзы снимаются по ТИПУ, а не по префиксу имени
/// (префиксная очистка молча снесла бы builtin'ы с общим префиксом).
/// </summary>
public interface IScriptTool : ITool
{
}

/// <summary>
/// Бандл сервисов для фабрики генерируемой тулзы (<c>Create</c>): те же доменные
/// сервисы, что и V1-тулзы и фасад agents — параллельной логики нет. Caller —
/// агент, зарегистрировавший тулзу (его профиль/роль видны фасаду).
/// </summary>
public sealed record ScriptServices(AgentsFacade Agents, TodoService? Todos, AgentId? Caller);

/// <summary>
/// Роль-гейт V2-поверхности (скрипты и генерируемые тулзы): директор/менеджер.
/// Воркеры живут на V1-тулзах. Гейт механический (роль из сессии), не в промпте;
/// сессия не найдена — отказ (тесты/гонки используют явный вызов с фиктивным id).
/// </summary>
internal static class ScriptAccess
{
    internal static string? Denial(AgentSupervisor supervisor, AgentId caller)
    {
        var role = supervisor.Sessions
            .FirstOrDefault(session => session.Agent.Id == caller)
            ?.Profile.EffectiveRole;
        return role is AgentRole.Director or AgentRole.Manager
            ? null
            : $"Error: V2-поверхность (скрипты и генерируемые тулзы) доступна директору " +
              $"и менеджеру (твоя роль: {role?.ToString() ?? "неизвестна"}).";
    }
}

/// <summary>
/// Генерация тулзы на ходу (SCRIPT_BUNDLES волна 2): агент пишет C#-исходник
/// тулзы → компиляция in-process (тот же конвейер, что у скриптов) → фабрика
/// <c>Create(ScriptServices)</c> → <see cref="IToolRegistry.TryRegister"/>
/// (коллизия → отказ, не тихий last-wins). Тулза рекламируется со СЛЕДУЮЩЕГО
/// хода (промпт per-turn). Ограничение волны 2: только в памяти — рестарт её
/// теряет (персистентность — волна 3, бандлы исходниками на диске).
///
/// Контракт исходника: ровно один публичный класс, реализующий
/// <see cref="IScriptTool"/>, с [Tool]-атрибутом, вложенным Args с
/// [ToolParameter]-свойствами и публичной статической
/// <c>IScriptTool Create(ScriptServices)</c>. Using-преамбула предвключена.
/// </summary>
[Tool(
    ToolNames.CreateTool,
    "Compile a C# source into a new tool and register it in the project registry. " +
    "The source must define exactly one public class implementing IScriptTool with a " +
    "[Tool] attribute, a nested Args class with [ToolParameter] properties, and a " +
    "public static IScriptTool Create(ScriptServices services). Usings are pre-included. " +
    "The tool is advertised from the next turn; remove it with remove_tool. " +
    "persist=true writes the source as a bundle manifest (config/bundles/<id>.json) so " +
    "the tool survives restarts (bundle auto-loads on host start).")]
public sealed class CreateToolTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;
    private readonly InMemoryToolRegistry _registry;
    private readonly string? _bundlesDir;
    private readonly ScriptEngine _engine = new();

    public CreateToolTool(
        AgentSupervisor supervisor, TodoService todos, InMemoryToolRegistry registry,
        string? bundlesDir = null)
    {
        _supervisor = supervisor;
        _todos = todos;
        _registry = registry;
        _bundlesDir = bundlesDir;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<CreateToolTool>();

    public sealed class Args
    {
        [ToolParameter(
            "C# source of the tool class: one public class implementing IScriptTool, " +
            "with [Tool] attribute, nested Args ([ToolParameter] properties) and " +
            "public static IScriptTool Create(ScriptServices services).", Required = true)]
        public string Code { get; set; } = string.Empty;

        [ToolParameter(
            "Write the source as a bundle manifest (config/bundles/<id>.json) so the " +
            "tool survives restarts. Default false (in-memory only).")]
        public bool Persist { get; set; }
    }

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (ScriptAccess.Denial(_supervisor, context.AgentId) is { } denial)
        {
            return Task.FromResult(denial);
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);
        if (string.IsNullOrWhiteSpace(args.Code))
        {
            return Task.FromResult("Error: исходник тулзы пуст");
        }

        var compiled = _engine.Compile(ScriptEngine.UsingsPrelude + args.Code);
        if (!compiled.Ok)
        {
            return Task.FromResult("Error: " + compiled.Diagnostics);
        }

        var types = compiled.Assembly!
            .GetTypes()
            .Where(type => type.IsPublic && typeof(IScriptTool).IsAssignableFrom(type))
            .ToList();
        if (types.Count != 1)
        {
            return Task.FromResult(
                $"Error: ожидается ровно один публичный класс IScriptTool, найдено {types.Count}");
        }

        var create = types[0].GetMethod("Create", BindingFlags.Public | BindingFlags.Static);
        if (create is null
            || create.GetParameters() is not [{ } parameter]
            || parameter.ParameterType != typeof(ScriptServices))
        {
            return Task.FromResult(
                $"Error: класс {types[0].Name} обязан иметь " +
                "public static IScriptTool Create(ScriptServices services)");
        }

        ITool tool;
        try
        {
            var created = create.Invoke(null, [new ScriptServices(
                new AgentsFacade(_supervisor, _todos, context.AgentId),
                _todos,
                context.AgentId)]);
            if (created is not ITool instance)
            {
                return Task.FromResult("Error: Create обязан вернуть экземпляр ITool");
            }

            tool = instance;
        }
        catch (TargetInvocationException ex)
        {
            return Task.FromResult("Error: " + (ex.InnerException?.Message ?? ex.Message));
        }

        if (!_registry.TryRegister(tool))
        {
            return Task.FromResult(
                $"Error: тулза '{tool.Definition.Name}' уже зарегистрирована — " +
                "выбери другое имя в [Tool] или сними старую через remove_tool");
        }

        // persist=true: исходник как манифест бандла (source-is-truth) — тулза
        // переживает рестарт (бандлы авто-грузятся на старте хоста, волна 3).
        var persisted = string.Empty;
        if (args.Persist)
        {
            if (_bundlesDir is null)
            {
                return Task.FromResult("Error: каталог бандлов не настроен — persist недоступен");
            }

            var manifest = new BundleManifest
            {
                Id = SanitizeId(tool.Definition.Name),
                Name = tool.Definition.Name,
                Sources = [new BundleSource { Path = tool.Definition.Name + ".cs", Content = args.Code }],
            };
            var errors = manifest.Validate();
            if (errors.Count > 0)
            {
                return Task.FromResult("Error: манифест: " + string.Join("; ", errors));
            }

            BundleStore.Save(_bundlesDir, manifest);
            persisted = $". Манифест сохранён: config/bundles/{manifest.Id}.json — автозагрузка на рестарте";
        }

        return Task.FromResult(
            $"Тулза '{tool.Definition.Name}' создана: будет рекламироваться тебе со следующего хода. " +
            "Снять: remove_tool" + persisted + ".");
    }

    /// <summary>Имя тулзы → безопасный id бандла (латиница/цифры/'-'/'_').</summary>
    private static string SanitizeId(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'
                ? c
                : '-');
        }

        return builder.Length > 0 ? builder.ToString() : "tool";
    }
}

/// <summary>
/// Снятие генерируемой тулзы (волна 2): type-aware очистка — снимаются ТОЛЬКО
/// IScriptTool с данным именем (прецедент MCP §21.3: префиксная очистка снесла
/// бы builtin'ы с общим префиксом).
/// </summary>
[Tool(
    ToolNames.RemoveTool,
    "Unregister a script-generated tool by name. Type-aware: only IScriptTool tools " +
    "are removed, builtin tools with the same name are untouched.")]
public sealed class RemoveToolTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly InMemoryToolRegistry _registry;

    public RemoveToolTool(AgentSupervisor supervisor, InMemoryToolRegistry registry)
    {
        _supervisor = supervisor;
        _registry = registry;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<RemoveToolTool>();

    public sealed class Args
    {
        [ToolParameter("Name of the script-generated tool to remove.", Required = true)]
        public string Name { get; set; } = string.Empty;
    }

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (ScriptAccess.Denial(_supervisor, context.AgentId) is { } denial)
        {
            return Task.FromResult(denial);
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);
        if (string.IsNullOrWhiteSpace(args.Name))
        {
            return Task.FromResult("Error: обязателен name");
        }

        var removed = _registry.UnregisterWhere(tool =>
            tool is IScriptTool
            && string.Equals(tool.Definition.Name, args.Name, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(removed > 0
            ? $"Тулза '{args.Name}' снята."
            : $"Error: генерируемая тулза '{args.Name}' не найдена");
    }
}