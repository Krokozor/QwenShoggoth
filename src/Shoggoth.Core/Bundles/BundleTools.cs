using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Scripts;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Bundles;

/// <summary>
/// Тулзы управления бандлами (SCRIPT_BUNDLES волна 3): статус, загрузка,
/// выгрузка, перезагрузка. Роль-гейт V2-поверхности (директор/менеджер) —
/// бандлы это код, а код V2-поверхности пишет директор/владелец.
/// </summary>
public static class BundleTools
{
    public static void RegisterAll(
        InMemoryToolRegistry registry, AgentSupervisor supervisor, BundleLoader loader)
    {
        registry.Register(new BundleStatusTool(supervisor, loader));
        registry.Register(new BundleLoadTool(supervisor, loader));
        registry.Register(new BundleUnloadTool(supervisor, loader));
        registry.Register(new BundleReloadTool(supervisor, loader));
    }
}

[Tool(
    ToolNames.BundleStatus,
    "List domain bundles: id, kind (source/builtin), loaded state, tool count, last error.")]
public sealed class BundleStatusTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly BundleLoader _loader;

    public BundleStatusTool(AgentSupervisor supervisor, BundleLoader loader)
    {
        _supervisor = supervisor;
        _loader = loader;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<BundleStatusTool>();

    /// <summary>Тулза ничего не принимает (просто перечисляет бандлы) — схема
    /// из пустого Args: {"type":"object","properties":{}}. Без вложенного Args
    /// ToolSchema.From бросает на регистрации (краш старта хоста).</summary>
    public sealed class Args
    {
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

        var builder = new StringBuilder("bundles:");
        foreach (var info in _loader.Status())
        {
            builder.AppendLine()
                .Append($"- {info.Id} [{info.Kind}] loaded={info.Loaded} tools={info.ToolCount}")
                .Append(info.Error is null ? "" : $" error={info.Error}");
        }

        return Task.FromResult(builder.ToString());
    }
}

[Tool(
    ToolNames.BundleLoad,
    "Load a domain bundle by id: source bundles compile against the harness API " +
    "(collectible ALC), builtin bundles register via the host composition root.")]
public sealed class BundleLoadTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly BundleLoader _loader;

    public BundleLoadTool(AgentSupervisor supervisor, BundleLoader loader)
    {
        _supervisor = supervisor;
        _loader = loader;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<BundleLoadTool>();

    public sealed class Args
    {
        [ToolParameter("Bundle id (config/bundles/<id>.json or builtin).", Required = true)]
        public string Id { get; set; } = string.Empty;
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
        var result = _loader.Load(args.Id, context.AgentId);
        return Task.FromResult(result.Ok ? result.Message : result.Message);
    }
}

[Tool(
    ToolNames.BundleUnload,
    "Unload a domain bundle: its tools are unregistered (type-aware), the " +
    "collectible ALC is released for GC.")]
public sealed class BundleUnloadTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly BundleLoader _loader;

    public BundleUnloadTool(AgentSupervisor supervisor, BundleLoader loader)
    {
        _supervisor = supervisor;
        _loader = loader;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<BundleUnloadTool>();

    public sealed class Args
    {
        [ToolParameter("Bundle id to unload.", Required = true)]
        public string Id { get; set; } = string.Empty;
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
        var result = _loader.Unload(args.Id);
        return Task.FromResult(result.Message);
    }
}

[Tool(
    ToolNames.BundleReload,
    "Reload a domain bundle: unload then load (recompile against the current harness API).")]
public sealed class BundleReloadTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly BundleLoader _loader;

    public BundleReloadTool(AgentSupervisor supervisor, BundleLoader loader)
    {
        _supervisor = supervisor;
        _loader = loader;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<BundleReloadTool>();

    public sealed class Args
    {
        [ToolParameter("Bundle id to reload.", Required = true)]
        public string Id { get; set; } = string.Empty;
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
        var result = _loader.Reload(args.Id, context.AgentId);
        return Task.FromResult(result.Message);
    }
}