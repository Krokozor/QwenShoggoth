using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Workflows;

/// <summary>
/// Шаблон команды (TEAM_SETUP): дерево агентов + снапшоты используемых профилей.
/// Глобальный конфиг (<c>config/workflows/*.json</c>), версионируется рядом с
/// профилями. Самодостаточен: <see cref="Profiles"/> несут снапшоты всех
/// профилей, на которые ссылается <see cref="Agents"/>, — шаблон можно передать
/// другому пользователю (мессенджер/репо) и применить без внешних зависимостей.
/// </summary>
public sealed class WorkflowTemplate
{
    /// <summary>Wire-формат шаблона (эволюция схемы: v1 — текущий).</summary>
    public const string CurrentFormat = "shoggoth.workflow/v1";

    /// <summary>Id шаблона (имя файла, безопасное: латиница/цифры/'-'/'_').</summary>
    public string Id { get; set; } = "";

    public string Format { get; set; } = CurrentFormat;

    /// <summary>Отображаемое имя команды («Доки + канбан»).</summary>
    public string Name { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Снапшоты профилей, используемых агентами шаблона.</summary>
    public List<AgentProfile> Profiles { get; set; } = [];

    /// <summary>Агенты команды (дерево через <see cref="WorkflowAgentSpec.ParentKey"/>).</summary>
    public List<WorkflowAgentSpec> Agents { get; set; } = [];

    /// <summary>
    /// Структурная валидация: непустое имя/агенты, уникальные ключи,
    /// существующие родители, отсутствие циклов, наличие профилей.
    /// Пустой список — шаблон валиден. Вызывается перед применением/импортом.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (Format != CurrentFormat)
        {
            errors.Add($"Unsupported format '{Format}' (expected {CurrentFormat})");
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add("Не задано имя шаблона");
        }

        if (Agents.Count == 0)
        {
            errors.Add("В шаблоне нет ни одного агента");
        }

        // Уникальные непустые ключи.
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Key))
            {
                errors.Add("Есть агент с пустым key");
                continue;
            }

            if (!seenKeys.Add(agent.Key))
            {
                errors.Add($"Дублирующийся key '{agent.Key}'");
            }
        }

        var byKey = Agents
            .Where(a => !string.IsNullOrWhiteSpace(a.Key))
            .GroupBy(a => a.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // Родители существуют + нет циклов (подъём по ParentKey с детектом повтора).
        foreach (var agent in Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Key))
            {
                continue;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var current = agent.Key;
            while (true)
            {
                if (!visited.Add(current))
                {
                    errors.Add($"Цикл в parentKey у агента '{agent.Key}'");
                    break;
                }

                if (!byKey.TryGetValue(current, out var node))
                {
                    errors.Add($"parentKey '{current}' не найден (агент '{agent.Key}')");
                    break;
                }

                if (node.ParentKey is null)
                {
                    break;
                }

                current = node.ParentKey;
            }
        }

        // Профили на месте (шаблон самодостаточен).
        var profileIds = new HashSet<string>(
            Profiles.Select(p => p.Id), StringComparer.Ordinal);
        foreach (var agent in Agents)
        {
            if (!profileIds.Contains(agent.ProfileId))
            {
                errors.Add(
                    $"Агент '{agent.Key}': профиль '{agent.ProfileId}' отсутствует в шаблоне");
            }
        }

        return errors;
    }
}

/// <summary>
/// Спецификация агента в шаблоне команды. <see cref="Key"/> — локальный
/// идентификатор внутри шаблона; <see cref="ParentKey"/> — ключ родителя
/// (null — корень). При применении ключи мапятся в реальные AgentId.
/// </summary>
public sealed class WorkflowAgentSpec
{
    /// <summary>Локальный ключ агента в шаблоне (уникален).</summary>
    public required string Key { get; set; }

    /// <summary>Id профиля (должен присутствовать в <see cref="WorkflowTemplate.Profiles"/>).</summary>
    public required string ProfileId { get; set; }

    /// <summary>Отображаемое имя (пусто — имя профиля).</summary>
    public string Name { get; set; } = "";

    /// <summary>Оверрайд системного промпта ноды (null — промпт профиля).</summary>
    public string? SystemPrompt { get; set; }

    /// <summary>Persistent: живёт между задачами, имеет историю.</summary>
    public bool Persistent { get; set; }

    /// <summary>Приоритет внутри слота (порядок в очереди на слот).</summary>
    public int SlotPriority { get; set; }

    /// <summary>Защита от удаления (TEAM_SETUP): выживет при применении воркфлоу.</summary>
    public bool Locked { get; set; }

    /// <summary>Ключ родителя (null — корень иерархии).</summary>
    public string? ParentKey { get; set; }
}