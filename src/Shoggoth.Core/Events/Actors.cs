namespace Shoggoth.Core.Events;

/// <summary>
/// Актор действия: кто сдвинул карточку / отправил сообщение / изменил состояние
/// (DESIGN.md §6.2, §8.2). Единственный источник строк для <see cref="DomainEvent.Actor"/>,
/// <c>TaskCard.CreatedBy</c> и <c>ChatMessage.From</c>.
///
/// Базовые акторы — фиксированный набор (константы). Актор агента — динамический
/// формат «agent:{id}» (задаёт <c>ToolContext.Actor</c>), поэтому для него —
/// префикс + хелперы, а не отдельная константа на каждый id.
/// </summary>
public static class Actors
{
    /// <summary>Человек (UI / прямой вызов).</summary>
    public const string Human = "human";

    /// <summary>Директор как актор канбана (когда действует от лица роли, не agent:{id}).</summary>
    public const string Director = "director";

    /// <summary>Хост/рантайм (системная маршрутизация, wake по событию хоста).</summary>
    public const string Runtime = "runtime";

    /// <summary>Сам рантайм (служебные события: ошибки, восстановление, компакция).</summary>
    public const string System = "system";

    /// <summary>Фоновая задача (background job).</summary>
    public const string Background = "background";

    /// <summary>Префикс актора агента: «agent:{id}».</summary>
    public const string AgentPrefix = "agent:";

    /// <summary>Собрать актора агента: «agent:{id}».</summary>
    public static string Agent(string agentId) => AgentPrefix + agentId;

    /// <summary>Является ли значение актором агента («agent:...»)?</summary>
    public static bool IsAgent(string? from) =>
        from is not null && from.StartsWith(AgentPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Разобрать id агента из «agent:{id}». Null, если это не актор агента
    /// (human/runtime/system) или префикс без id.
    /// </summary>
    public static string? ParseAgentId(string? from) =>
        IsAgent(from) && from!.Length > AgentPrefix.Length ? from[AgentPrefix.Length..] : null;
}