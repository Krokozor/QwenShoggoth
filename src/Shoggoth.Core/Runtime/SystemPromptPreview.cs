using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Инспекция системного промпта для отладки (SHELF_PROMPT): собранный на ход
/// промпт, разложенный по слоям — ручная часть (оверрайд ноды или профиль) и
/// процедурная (корень проекта, индекс полок, домейн-API, слои памяти) — плюс
/// список рекламируемых тулз. Собирается <see cref="AgentSupervisor"/>
/// через тот же <c>BuildPromptParts</c>, что и ход: инспекция и запрос
/// совпадают по построению (вопрос владельца: «из чего точно состоит
/// системный промпт»). Запечённое system-сообщение в истории UI показывает
/// только базу — этот инспектор показывает то, что реально видит модель.
/// </summary>
public sealed record SystemPromptPreview
{
    /// <summary>Ручная часть: оверрайд ноды или промпт профиля.</summary>
    public required string BasePrompt { get; init; }

    /// <summary>Источник ручной части: "override" / "profile" / "empty".</summary>
    public required string BasePromptSource { get; init; }

    /// <summary>Процедурная часть: корень проекта («## Корень проекта»).</summary>
    public required string ProjectBlock { get; init; }

    /// <summary>Процедурная часть: индекс полок (<see cref="ShelfIndex"/>).</summary>
    public required string ShelfIndex { get; init; }

    /// <summary>Процедурная часть: индекс домейн-API (<c>DomainApiIndex</c>).</summary>
    public required string DomainApi { get; init; }

    /// <summary>Процедурная часть: слои памяти L1–L3.</summary>
    public required string LayersBlock { get; init; }

    /// <summary>Собранный промпт целиком — то, что реально видит модель.</summary>
    public required string Assembled { get; init; }

    /// <summary>Тулзы, попавшие в промпт (рекламируемые), сгруппированы по полке.</summary>
    public required IReadOnlyList<AdvertisedTool> Tools { get; init; }
}

/// <summary>
/// Рекламируемая тулза: имя + полка (null = Core — всегда в промпте).
/// <see cref="Shelf"/> — нижний регистр для группировки в инспекторе.
/// </summary>
public sealed record AdvertisedTool(string Name, ToolGroup? Group)
{
    /// <summary>Имя полки для группировки; "core" для тулз без группы.</summary>
    public string Shelf => Group?.ToString().ToLowerInvariant() ?? "core";
}
