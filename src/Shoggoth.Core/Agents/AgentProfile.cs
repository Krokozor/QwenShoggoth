namespace Shoggoth.Core.Agents;

/// <summary>
/// Профиль агента — данные, а не класс (DESIGN.md §16.15): системный промпт,
/// тулзы, лимиты, пиннинг сервера. Хранится в config/profiles/*.json, версионируется.
/// </summary>
public sealed class AgentProfile
{
    public required string Id { get; init; }

    public string Name { get; set; } = "";

    public string SystemPrompt { get; set; } = "";

    /// <summary>
    /// Формат отчёта — забота профиля, харнесс маршрутизирует текст как есть
    /// (DESIGN.md §4.3, решение владельца 2026-12-10).
    /// </summary>
    public string ResultContract { get; set; } = "";

    /// <summary>Разрешённые имена тулз; пусто = все доступные (минус DeniedTools).</summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>
    /// Чёрный список, применяется ПЕРЕД AllowedTools (паттерн субагента QP:
    /// без spawn/rebuild — DESIGN.md §16.4).
    /// </summary>
    public List<string> DeniedTools { get; set; } = [];

    /// <summary>Пиннинг сервера (id endpoint'а из servers.json); null = любой доступный.</summary>
    public string? ServerId { get; set; }

    /// <summary>
    /// Цвет отображения профиля (CHAT_STYLE_EDGES волна 3): «#rrggbb» или null.
    /// UI: рамка assistant-сообщений, шапка ноды в /workspace, карточка в
    /// /agents — «директор одним цветом, воркеры другим». Перед попаданием в
    /// style-атрибут валидируется ChatStyle.SanitizeColor (профиль —
    /// пользовательский JSON: CSS-инъекция через конфиг недопустима).
    /// </summary>
    public string? Color { get; set; }

    public AgentLimits Limits { get; set; } = new();
}

/// <summary>Лимиты генерации и цикла (аналог SamplerProfile, DESIGN.md §16.15).</summary>
public sealed class AgentLimits
{
    public int MaxToolCallsPerTurn { get; set; } = 50;

    public int MaxTurns { get; set; } = 200;

    public double Temperature { get; set; } = 0.2;

    public int MaxTokens { get; set; } = 4096;

    // ── Семплер (null = не отправлять серверу, дефолт сервера) ────────────

    public double? TopP { get; set; }

    public int? TopK { get; set; }

    public double? PresencePenalty { get; set; }

    public double? FrequencyPenalty { get; set; }

    public double? RepetitionPenalty { get; set; }

    public double? MinP { get; set; }

    public int? Seed { get; set; }

    // ── Thinking (Qwen3-подобные модели; llama.cpp chat_template_kwargs) ──

    /// <summary>Включить/выключить размышления модели (enable_thinking).</summary>
    public bool? EnableThinking { get; set; }

    /// <summary>Сохранять размышления в контексте следующих ходов (preserve_thinking).</summary>
    public bool? PreserveThinking { get; set; }

    /// <summary>Усилие размышления: low/medium/high (reasoning_effort).</summary>
    public string? ReasoningEffort { get; set; }
}