using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Agents;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Chat;
using Shoggoth.Core.IO;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools.Images;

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
        V2KanbanService kanbanV2,
        AgentSupervisor supervisor,
        PinnedFilesService pinnedFiles)
    {
        registry.Register(new SpawnAgentTool(supervisor, kanbanV2));
        registry.Register(new KillAgentTool(supervisor));
        registry.Register(new ClearAgentHistoryTool(supervisor));
        registry.Register(new SendToAgentTool(supervisor));
        registry.Register(new ListAgentsTool(supervisor));
        registry.Register(new SetSlotPriorityTool(supervisor));
        registry.Register(new SetSamplingTool(supervisor));
        registry.Register(new AgentStatusTool(supervisor));
        registry.Register(new ReadAgentTool(supervisor));
        registry.Register(new PinFileTool(pinnedFiles, supervisor));
        registry.Register(new UnpinFileTool(pinnedFiles, supervisor));
    }
}

[Tool(
    ToolNames.SpawnAgent,
    "Spawn an agent by profile. Returns the agent id. " +
    "Pass task_id (a V2 kanban card id, a number) to assign the card: the agent receives its " +
    "full contract (description, todo, attachments, card folder) in one message and wakes up. " +
    "For a standalone assignment without a card use first_message (it replaces the card contract).")]
public sealed class SpawnAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;
    private readonly V2KanbanService _kanban;

    public SpawnAgentTool(AgentSupervisor supervisor, V2KanbanService kanban)
    {
        _supervisor = supervisor;
        _kanban = kanban;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<SpawnAgentTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Profile id", Required = true)]
        public string ProfileId { get; set; } = "";

        [ToolParameter("Agent name (defaults to the profile id)")]
        public string Name { get; set; } = "";

        [ToolParameter("Persistent (lives between tasks)")]
        public bool Persistent { get; set; }

        [ToolParameter("Full assignment text instead of the card contract. State the goal, paths, acceptance criteria and constraints.")]
        public string FirstMessage { get; set; } = "";

        [ToolParameter("Optional: V2 kanban card id (a number, e.g. 42 for T-42) to assign the agent")]
        public int TaskId { get; set; }

        [ToolParameter("Server slot priority: when slots are scarce, agents with higher priority are served first (0 - normal)")]
        public int SlotPriority { get; set; }

        [ToolParameter("Server priority override for this agent: ordered endpoint ids, first = preferred. Omit to inherit the profile's server preference.")]
        public List<string> Servers { get; set; } = [];
    }

    // У прямых подключений и исполнителей остаётся прежняя схема и тот же префикс запроса.
    internal static ToolDefinition WithGatewayModel(ToolDefinition definition)
    {
        var schema = JsonNode.Parse(definition.ParametersJsonSchema)!;
        schema["properties"]!["gateway_model"] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Optional exact model ID from the gateway catalog. Prefer this model using normal server pinning and failover. Omit for profile defaults and automatic routing.",
        };
        return definition with { ParametersJsonSchema = schema.ToJsonString() };
    }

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
        var firstMessage = ToolArguments.GetString(document, "first_message");
        var hasTask = ToolArguments.TryGetInt(document, "task_id", out var cardId);

        var slotPriority = ToolArguments.GetInt(document, "slot_priority");
        var gatewayModel = ToolArguments.GetString(document, "gateway_model");
        if (document.RootElement.TryGetProperty("gateway_model", out _) && string.IsNullOrWhiteSpace(gatewayModel))
            return "Error: укажите точный ID модели шлюза или уберите gateway_model";

        var servers = ToolArguments.GetStringArray(document, "servers");
        if (servers is { Count: > 0 } && !string.IsNullOrWhiteSpace(gatewayModel))
            return "Error: servers и gateway_model взаимоисключающи — выберите одно";

        // Карточку валидируем ДО спавна: не оставляем сира без задачи (образ D-19).
        if (hasTask)
        {
            var lookup = _kanban.Lookup(cardId);
            if (lookup != V2CardLookup.Found)
            {
                var why = lookup switch
                {
                    V2CardLookup.Deleted => $"task {V2ManagementTools.DisplayId(cardId)} was deleted",
                    V2CardLookup.Damaged => $"task {V2ManagementTools.DisplayId(cardId)} is damaged (card.json unreadable)",
                    _ => $"task {V2ManagementTools.DisplayId(cardId)} not found",
                };
                return $"Error: {why}";
            }
        }

        AgentId id;
        try
        {
            // При task_id первое сообщение не шлём через спавн — его выдаём после
            // назначения (контракт карточки или first_message вместо него).
            id = await _supervisor.SpawnAsync(
                profileId, name, persistent, context.Actor, slotPriority, context.AgentId,
                gatewayModel: gatewayModel, serverPreference: servers,
                firstMessage: hasTask ? null : firstMessage);
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }

        // Назначение карточки + выдача контракта (та же логика, что в assign_task).
        // Сбой назначения — убиваем агента, чтобы не оставлять сира без задачи.
        if (hasTask)
        {
            try
            {
                _kanban.Assign(cardId, id.Value, context.Actor);
                var message = string.IsNullOrWhiteSpace(firstMessage)
                    ? V2ManagementTools.BuildCardContract(_kanban, cardId)
                    : firstMessage;
                _supervisor.Send(id, message, context.Actor, wake: true);
            }
            catch (Exception ex)
            {
                await _supervisor.Kill(id, CancellationToken.None);
                return $"Error: не удалось назначить {V2ManagementTools.DisplayId(cardId)} агенту: {ex.Message}. Агент остановлен.";
            }
        }

        return $"Агент '{name}' заспавнен: id={id.Value}" +
               (hasTask ? $", задача {V2ManagementTools.DisplayId(cardId)} назначена" : "") +
               (slotPriority != 0 ? $", приоритет слотов {slotPriority}" : "");
    }
}

[Tool(ToolNames.KillAgent, "Kill an agent (the session is deleted, history stays on disk).")]
public sealed class KillAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public KillAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<KillAgentTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";
    }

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

/// <summary>
/// Очистка контекста подчинённого (тулза clear_agent_history): юзкейс — юзер
/// настроил агента (промпт/роль/модель), директор выдаёт ему свежую задачу, где
/// старый контекст протечка и вредит. Разговор срезается до system-промпта,
/// inbox — полностью. В ходе агента отказывает (та же честность, что у хирургии
/// истории): директор может дождаться простоя или убить агента.
/// </summary>
[Tool(
    ToolNames.ClearAgentHistory,
    "Clear an agent's conversation context: history is reduced to the system prompt and " +
    "the inbox is emptied (old tasks do not leak into the new one). Use when assigning a " +
    "fresh task to an already-configured agent whose old context is irrelevant or harmful. " +
    "Refuses while the agent is mid-turn.")]
public sealed class ClearAgentHistoryTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public ClearAgentHistoryTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<ClearAgentHistoryTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";
    }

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

        var (ok, message) = _supervisor.ClearHistory(session.Agent.Id);
        return ok ? message : $"Error: {message}";
    }
}

[Tool(
    ToolNames.SendToAgent,
    "Send a message to an agent (by id, name, or «agent:{id}» actor format). " +
    "The agent wakes up and processes it.")]
public sealed class SendToAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SendToAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<SendToAgentTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id, name, or «agent:{id}»", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("Message text", Required = true)]
        public string Text { get; set; } = "";

        [ToolParameter("Image paths to attach (data-root-relative: agents/<id>/uploads/... or agents/<id>/attachments/...). Only your own files, only png/jpeg/gif/webp.")]
        public List<string> Attachments { get; set; } = [];
    }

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

[Tool(
    ToolNames.ListAgents,
    "List live agents: id, name, state, task, slot queue position if waiting, last report.")]
public sealed class ListAgentsTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public ListAgentsTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<ListAgentsTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); у тулзы нет параметров.</summary>
    public sealed class Args
    {
    }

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
            if (_supervisor.QueueFor(session.Agent.Id) is { } wait)
                line += $" {wait.Label} ({wait.ServerId})";
            if (session.Agent.SlotPriority != 0)
            {
                line += $" приоритет_внутри_слота={session.Agent.SlotPriority}";
            }

            if (session.LastReport is { } report)
            {
                line += $" отчёт: {TextTruncate.Truncate(report, 80)}";
            }

            return line;
        });
        return Task.FromResult(string.Join("\n", lines));
    }

}

/// <summary>
/// Изменить приоритет агента на серверные слоты (DESIGN.md §5.2):
/// при нехватке слотов endpoint'а агенты с большим приоритетом
/// обслуживаются раньше.
/// </summary>
[Tool(
    ToolNames.SetSlotPriority,
    "Change an agent's server slot priority (higher - served earlier when slots are scarce).")]
public sealed class SetSlotPriorityTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SetSlotPriorityTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<SetSlotPriorityTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("New priority (0 - normal)", Required = true)]
        public int Priority { get; set; }
    }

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
            $"Приоритет в очереди на слот сервера агента {session.Agent.Name} → {priority}");
    }
}

/// <summary>
/// Горячая замена параметров семплера агента (set_agent_sampling): директор/
/// менеджер правит temperature/top_p/… «залупившегося» агента без рестарта.
/// Оверрайд действует со следующего хода, персистится в state.json.
/// </summary>
[Tool(
    ToolNames.SetAgentSampling,
    "Hot-override an agent's sampler parameters (temperature, top_p, top_k, penalties, seed, max_tokens). " +
    "Takes effect from the agent's next turn; omitted/null fields keep the profile value. " +
    "reset=true clears all overrides.")]
public sealed class SetSamplingTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public SetSamplingTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<SetSamplingTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("0..2")]
        public double Temperature { get; set; }

        [ToolParameter("0..1")]
        public double TopP { get; set; }

        [ToolParameter(">= 0")]
        public int TopK { get; set; }

        [ToolParameter("-2..2")]
        public double PresencePenalty { get; set; }

        [ToolParameter("-2..2")]
        public double FrequencyPenalty { get; set; }

        [ToolParameter("> 0")]
        public double RepetitionPenalty { get; set; }

        [ToolParameter("Seed")]
        public int Seed { get; set; }

        [ToolParameter("1..4194304")]
        public int MaxTokens { get; set; }

        [ToolParameter("Clear all overrides (back to profile)")]
        public bool Reset { get; set; }
    }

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

        // reset: true — сбросить все оверрайды (вернуться к профилю).
        if (ToolArguments.GetBool(document, "reset"))
        {
            _supervisor.SetSamplingOverride(session.Agent.Id, null);
            return Task.FromResult($"Оверрайды семплера агента {session.Agent.Name} сброшены — значения из профиля");
        }

        var sampling = new AgentSamplingOverride
        {
            Temperature = GetDouble(document, "temperature"),
            TopP = GetDouble(document, "top_p"),
            TopK = GetInt(document, "top_k"),
            PresencePenalty = GetDouble(document, "presence_penalty"),
            FrequencyPenalty = GetDouble(document, "frequency_penalty"),
            RepetitionPenalty = GetDouble(document, "repetition_penalty"),
            Seed = GetInt(document, "seed"),
            MaxTokens = GetInt(document, "max_tokens"),
        };
        if (!sampling.HasAny)
        {
            return Task.FromResult("Error: не задан ни один параметр семплера (используй reset: true для сброса)");
        }

        // Валидация диапазонов — та же логика, что у профилей моделей
        // (ModelProfile.Validate): собираем оверрайд как профиль и гоняем Check.
        try
        {
            Validate(sampling);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }

        _supervisor.SetSamplingOverride(session.Agent.Id, sampling);
        return Task.FromResult(
            $"Оверрайд семплера агента {session.Agent.Name}: {Describe(sampling)} (действует со следующего хода)");
    }

    /// <summary>Диапазоны как у ModelProfile.Validate (тем же значениям — те же границы).</summary>
    private static void Validate(AgentSamplingOverride sampling)
    {
        static void Check(double? value, double min, double max, string field)
        {
            if (value is double n && (!double.IsFinite(n) || n < min || n > max))
                throw new ArgumentException($"{field} — от {min} до {max}.");
        }

        Check(sampling.Temperature, 0, 2, "Температура");
        Check(sampling.TopP, 0, 1, "Top P");
        Check(sampling.PresencePenalty, -2, 2, "Presence penalty");
        Check(sampling.FrequencyPenalty, -2, 2, "Frequency penalty");
        if (sampling.RepetitionPenalty is double penalty && (!double.IsFinite(penalty) || penalty <= 0))
            throw new ArgumentException("Repetition penalty должен быть положительным.");
        if (sampling.TopK is int topK && topK < 0)
            throw new ArgumentException("Top K — от 0.");
        if (sampling.MaxTokens is int maxTokens && (maxTokens < 1 || maxTokens > 4194304))
            throw new ArgumentException("Max tokens — от 1 до 4 194 304.");
    }

    /// <summary>Человекочитаемый список заданных параметров (для отчёта тулзы).</summary>
    private static string Describe(AgentSamplingOverride sampling)
    {
        var parts = new List<string>();
        if (sampling.Temperature is double temperature) parts.Add($"temperature={temperature}");
        if (sampling.TopP is double topP) parts.Add($"top_p={topP}");
        if (sampling.TopK is int topK) parts.Add($"top_k={topK}");
        if (sampling.PresencePenalty is double presence) parts.Add($"presence_penalty={presence}");
        if (sampling.FrequencyPenalty is double frequency) parts.Add($"frequency_penalty={frequency}");
        if (sampling.RepetitionPenalty is double repetition) parts.Add($"repetition_penalty={repetition}");
        if (sampling.Seed is int seed) parts.Add($"seed={seed}");
        if (sampling.MaxTokens is int maxTokens) parts.Add($"max_tokens={maxTokens}");
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Double-параметр: отсутствует/null → null (взять из профиля); невалидное
    /// значение → исключение (реестр превратит в "Error: ..." — строгость
    /// ToolArguments, тихий fallback скрывал бы ошибку от модели).
    /// </summary>
    private static double? GetDouble(JsonDocument document, string property)
    {
        if (!TryGetProperty(document, property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        // Строка «0.7» — модель часто кавычит числа; мусор — исключение.
        if (value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException(
            $"неверное значение параметра '{property}': ожидалось число, получено {value.GetRawText()}");
    }

    /// <summary>Int-параметр: отсутствует/null → null; иначе строгий разбор ToolArguments.</summary>
    private static int? GetInt(JsonDocument document, string property) =>
        TryGetProperty(document, property, out _) ? ToolArguments.GetInt(document, property) : null;

    /// <summary>Свойство присутствует и не null (JSON-null = «не задан», как в ToolArguments).</summary>
    private static bool TryGetProperty(JsonDocument document, string property, out JsonElement value)
    {
        value = default;
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(property, out value)
            && value.ValueKind != JsonValueKind.Null;
    }
}

/// <summary>
/// Диагностика живого агента (паттерн subagent_status из QwenPlayground):
/// идёт ли ход, хвост последнего отчёта, токены, ошибки. Читает состояние
/// без побочных эффектов.
/// </summary>
[Tool(
    ToolNames.AgentStatus,
    "Agent diagnostics (by id or name): state, whether a turn is running, " +
    "slot queue position and requests ahead if waiting, last report, token usage, errors. No side effects.")]
public sealed class AgentStatusTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public AgentStatusTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<AgentStatusTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";
    }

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
            $"- Профиль: {agent.ProfileId}",
            $"- Приоритет в очереди на слот сервера: {agent.SlotPriority}, серверы: {(agent.ServerPreference is { Count: > 0 } pref ? string.Join(" → ", pref) : "по профилю/авто")}",
            $"- Токены: prompt={session.PromptTokens}, completion={session.CompletionTokens}",
            $"- Сообщений в истории: {session.ConversationSnapshot().Count}",
        };

        if (_supervisor.QueueFor(agent.Id) is { } wait)
            lines.Add($"- {wait.Label} ({wait.ServerId})");

        lines.Add(session.LastReport is { } report
            ? $"- Последний отчёт: {TextTruncate.Truncate(report, 300)}"
            : "- Последний отчёт: (нет)");

        lines.Add(session.LastError is not null
            ? $"- ОШИБКА: {TextTruncate.Truncate(session.LastError, 300)}"
            : "- Ошибок нет");

        return Task.FromResult(string.Join("\n", lines));
    }

}

/// <summary>
/// Прочитать последние сообщения агента (паттерн subagent_read): процесс работы,
/// а не только финальный отчёт. Историю сессии не меняет; единственный побочный
/// эффект — запись ребра «читатель → прочитанный» в AgentLinkTracker (визуализация
/// графа /workspace, WORKSPACE_AESTHETICS).
/// </summary>
[Tool(
    ToolNames.ReadAgent,
    "Read the last N messages of an agent (by id or name): " +
    "what it was doing, which tools it called. Default: 5.")]
public sealed class ReadAgentTool : ITool
{
    private readonly AgentSupervisor _supervisor;

    public ReadAgentTool(AgentSupervisor supervisor) => _supervisor = supervisor;

    public ToolDefinition Definition { get; } = ToolSchema.From<ReadAgentTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("How many recent messages (default 5)")]
        public int Last { get; set; }
    }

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

        // WORKSPACE_AESTHETICS (активность): чтение чужой истории — таргетированное
        // событие. Пишем связь «читатель → прочитанный», чтобы граф нарисовал
        // ребро-поток и пропульсировал его (направление: чьё внимание на кого).
        // Self-read и не-акторы AgentLinkTracker игнорирует сам.
        _supervisor.Links.Record(context.AgentId.Value, session.Agent.Id.Value, DateTimeOffset.UtcNow);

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
            lines.Add(TextTruncate.Truncate(message.Content, 500));
            if (message.ToolCalls.Count > 0)
            {
                lines.Add($"[тулзы: {string.Join(", ", message.ToolCalls.Select(call => call.Name))}]");
            }

            lines.Add("");
        }

        return Task.FromResult(string.Join("\n", lines));
    }

}

/// <summary>
/// Закрепить файл отчёта на панели рабочего пространства (WORKSPACE_V2).
/// Директор пинит файлы, которые важно держать на виду; человек — через UI.
/// </summary>
[Tool(
    ToolNames.PinFile,
    "Pin an agent report file to the workspace panel " +
    "(list of pinned files + reader). Path - relative, " +
    "inside the agent's working directory.")]
public sealed class PinFileTool : ITool
{
    private readonly PinnedFilesService _pinned;
    private readonly AgentSupervisor _supervisor;

    public PinFileTool(PinnedFilesService pinned, AgentSupervisor supervisor)
    {
        _pinned = pinned;
        _supervisor = supervisor;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<PinFileTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("File path (relative to the agent's workdir)", Required = true)]
        public string Path { get; set; } = "";
    }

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
[Tool(ToolNames.UnpinFile, "Remove a file from the workspace pinned-files panel.")]
public sealed class UnpinFileTool : ITool
{
    private readonly PinnedFilesService _pinned;
    private readonly AgentSupervisor _supervisor;

    public UnpinFileTool(PinnedFilesService pinned, AgentSupervisor supervisor)
    {
        _pinned = pinned;
        _supervisor = supervisor;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<UnpinFileTool>();

    /// <summary>Схема — из атрибутов (единый стиль QP); парсинг — в ExecuteAsync.</summary>
    public sealed class Args
    {
        [ToolParameter("Agent id or name", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("File path", Required = true)]
        public string Path { get; set; } = "";
    }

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
