using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Bundles;

/// <summary>Строка статуса бандла для bundle_status.</summary>
public sealed record BundleInfo(string Id, string Name, string Kind, bool Loaded, int ToolCount, string? Error);

/// <summary>Результат операции загрузки/выгрузки (текст для агента).</summary>
public sealed record BundleOpResult(bool Ok, string Message);

/// <summary>
/// Загрузчик бандлов (SCRIPT_BUNDLES волна 3): source-бандлы компилируются
/// in-process против API ядра в collectible AssemblyLoadContext (hot-unload:
/// выгрузка = снять тулзы + сбросить ссылку на ALC, GC соберёт сборку);
/// builtin-бандлы (браузер) регистрируются delegate'ом композиционного корня.
///
/// Source-is-truth: манифест на диске — истина, загрузка компилирует свежей;
/// сломанный бандл после обновления харнесса = compile-error при загрузке,
/// не тихий runtime-сбой. Compile-гейт: не зарегистрировали — не отчитались.
/// </summary>
public sealed class BundleLoader
{
    private readonly string _bundlesDir;
    private readonly AgentSupervisor _supervisor;
    private readonly TodoService _todos;
    private readonly InMemoryToolRegistry _registry;
    private readonly ScriptEngine _engine = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, BundleInstance> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Builtin> _builtins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    private sealed class BundleInstance
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Kind { get; init; }
        public AssemblyLoadContext? Context { get; init; }
        public List<ITool> Tools { get; } = [];
    }

    private sealed record Builtin(string Name, Func<IReadOnlyList<ITool>> Register);

    public BundleLoader(
        string bundlesDir, AgentSupervisor supervisor, TodoService todos, InMemoryToolRegistry registry)
    {
        _bundlesDir = bundlesDir;
        _supervisor = supervisor;
        _todos = todos;
        _registry = registry;
    }

    /// <summary>
    /// Регистрация builtin-бандла (композиционный корень хоста): delegate сам
    /// регистрирует тулзы в реестр и возвращает их — загрузчик трекает список
    /// для type-aware выгрузки.
    /// </summary>
    public void RegisterBuiltin(string id, string name, Func<IReadOnlyList<ITool>> register)
    {
        lock (_gate)
        {
            _builtins[id] = new Builtin(name, register);
        }
    }

    /// <summary>Загрузка бандла: builtin по delegate'у либо source-манифест с диска.</summary>
    public BundleOpResult Load(string id, AgentId? caller = null)
    {
        lock (_gate)
        {
            if (_loaded.ContainsKey(id))
            {
                return new BundleOpResult(true, $"бандл '{id}' уже загружен");
            }
        }

        lock (_gate)
        {
            if (_builtins.TryGetValue(id, out var builtin))
            {
                return LoadBuiltin(id, builtin);
            }
        }

        return LoadSource(id, caller);
    }

    private BundleOpResult LoadBuiltin(string id, Builtin builtin)
    {
        IReadOnlyList<ITool> tools;
        try
        {
            tools = builtin.Register();
        }
        catch (Exception ex)
        {
            return Fail(id, $"регистрация builtin-бандла: {ex.Message}");
        }

        var instance = new BundleInstance { Id = id, Name = builtin.Name, Kind = "builtin" };
        instance.Tools.AddRange(tools);
        lock (_gate)
        {
            _loaded[id] = instance;
            _errors.Remove(id);
        }

        return new BundleOpResult(true, $"бандл '{id}' загружен: тулз {instance.Tools.Count}");
    }

    private BundleOpResult LoadSource(string id, AgentId? caller)
    {
        BundleManifest manifest;
        try
        {
            var path = BundleStore.PathFor(_bundlesDir, id);
            if (!File.Exists(path))
            {
                return Fail(id, $"манифест не найден: {path}");
            }

            manifest = JsonSerializer.Deserialize<BundleManifest>(
                File.ReadAllText(path), DomainJson.Options)
                         ?? throw new InvalidOperationException("битый манифест");
        }
        catch (Exception ex)
        {
            return Fail(id, ex.Message);
        }

        var errors = manifest.Validate();
        if (errors.Count > 0)
        {
            return Fail(id, string.Join("; ", errors));
        }

        var context = new AssemblyLoadContext("bundle-" + id, isCollectible: true);
        // Using-преамбула предвключена в КАЖДЫЙ исходник (конвенция create_tool):
        // автор бандла пишет классы, а не using-директивы.
        var compiled = _engine.Compile(
            [.. manifest.Sources.Select(source =>
                new ScriptSource(source.Path, ScriptEngine.UsingsPrelude + source.Content))],
            context);
        if (!compiled.Ok)
        {
            return Fail(id, compiled.Diagnostics);
        }

        var types = compiled.Assembly!
            .GetTypes()
            .Where(type => type.IsPublic && typeof(IScriptTool).IsAssignableFrom(type))
            .ToList();
        if (types.Count == 0)
        {
            return Fail(id, "в бандле нет публичных классов IScriptTool");
        }

        var services = new ScriptServices(
            new AgentsFacade(_supervisor, _todos, caller), _todos, caller);
        var instance = new BundleInstance
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(manifest.Name) ? id : manifest.Name,
            Kind = "source",
            Context = context,
        };

        foreach (var type in types)
        {
            var create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.Static);
            if (create is null
                || create.GetParameters() is not [{ } parameter]
                || parameter.ParameterType != typeof(ScriptServices))
            {
                UnregisterTools(instance);
                return Fail(id, $"класс {type.Name} без public static Create(ScriptServices)");
            }

            var created = create.Invoke(null, [services]);
            if (created is not ITool tool)
            {
                UnregisterTools(instance);
                return Fail(id, $"Create класса {type.Name} вернул не ITool");
            }

            if (!_registry.TryRegister(tool))
            {
                UnregisterTools(instance);
                return Fail(id, $"тулза '{tool.Definition.Name}' уже зарегистрирована");
            }

            instance.Tools.Add(tool);
        }

        lock (_gate)
        {
            _loaded[id] = instance;
            _errors.Remove(id);
        }

        return new BundleOpResult(true, $"бандл '{id}' загружен: тулз {instance.Tools.Count}");
    }

    /// <summary>Выгрузка: снять тулзы (type-aware по списку бандла) и сбросить ALC.</summary>
    public BundleOpResult Unload(string id)
    {
        BundleInstance instance;
        lock (_gate)
        {
            if (!_loaded.TryGetValue(id, out instance!))
            {
                return new BundleOpResult(false, $"бандл '{id}' не загружен");
            }

            _loaded.Remove(id);
        }

        var removed = UnregisterTools(instance);
        // ALC collectible: ссылка сброшена — GC соберёт сборку недетерминированно
        // (детерминированного unload в .NET нет); тулзы сняты сразу.
        return new BundleOpResult(true, $"бандл '{id}' выгружен: тулз снято {removed}");
    }

    public BundleOpResult Reload(string id, AgentId? caller = null)
    {
        var unloaded = Unload(id);
        if (!unloaded.Ok && !unloaded.Message.Contains("не загружен", StringComparison.Ordinal))
        {
            return unloaded;
        }

        return Load(id, caller);
    }

    /// <summary>
    /// ALC бандла (internal: тесты проверяют collectible-флаг — hot-unload
    /// невозможен без него; дефолтный ALC не выгружается никогда).
    /// </summary>
    internal AssemblyLoadContext? ContextOf(string id)
    {
        lock (_gate)
        {
            return _loaded.TryGetValue(id, out var instance) ? instance.Context : null;
        }
    }

    /// <summary>Статусы: загруженные + builtin + манифесты на диске.</summary>
    public IReadOnlyList<BundleInfo> Status()
    {
        lock (_gate)
        {
            var ids = _loaded.Keys
                .Concat(_builtins.Keys)
                .Concat(BundleStore.Load(_bundlesDir).Select(manifest => manifest.Id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.Ordinal);

            return [.. ids.Select(id =>
            {
                _loaded.TryGetValue(id, out var instance);
                var kind = instance?.Kind
                           ?? (_builtins.ContainsKey(id) ? "builtin" : "source");
                return new BundleInfo(
                    id,
                    instance?.Name ?? (kind == "builtin" ? _builtins[id].Name : id),
                    kind,
                    instance is not null,
                    instance?.Tools.Count ?? 0,
                    _errors.GetValueOrDefault(id));
            })];
        }
    }

    /// <summary>
    /// Автозагрузка манифестов с диска (старт хоста): сбой одного бандла не
    /// роняет старт — ошибки собираются в список для журнала хоста.
    /// </summary>
    public IReadOnlyList<(string Id, string Error)> LoadAllFromStore()
    {
        var failures = new List<(string Id, string Error)>();
        foreach (var manifest in BundleStore.Load(_bundlesDir))
        {
            var result = Load(manifest.Id);
            if (!result.Ok)
            {
                failures.Add((manifest.Id, result.Message));
            }
        }

        return failures;
    }

    private int UnregisterTools(BundleInstance instance) =>
        _registry.UnregisterWhere(tool => instance.Tools.Contains(tool));

    private BundleOpResult Fail(string id, string error)
    {
        lock (_gate)
        {
            _errors[id] = error;
        }

        return new BundleOpResult(false, $"Error: бандл '{id}': {error}");
    }
}