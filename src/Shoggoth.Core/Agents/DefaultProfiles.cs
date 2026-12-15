namespace Shoggoth.Core.Agents;

/// <summary>
/// Id дефолтных (встроенных) профилей агентов — config/profiles/*.json, дефолты
/// создаёт <c>ProfileLoader</c>. Директор — особый профиль (DESIGN.md §3.3, §4.5):
/// директор = обычный агент, но с тулзами управления и особым статусом
/// (DirectorId, приоритет слотов).
///
/// Имя — DefaultProfiles (не Profiles/ProfileIds): в AgentSupervisor уже есть
/// члены <c>Profiles</c> (реестр) и <c>ProfileIds</c> (ключи реестра), которые
/// затенили бы имя класса.
/// </summary>
public static class DefaultProfiles
{
    /// <summary>
    /// Директор — управляет канбаном, спавнит/убивает агентов. Id профиля
    /// совпадает с <see cref="Events.Actors.Director"/> («director») — но это
    /// разные сущности: здесь id профиля (config/profiles/director.json),
    /// там — актор канбана. Не сливай в одну константу.
    /// </summary>
    public const string Director = "director";

    /// <summary>Менеджер — координирует воркеров (средний уровень иерархии).</summary>
    public const string Manager = "manager";

    /// <summary>Воркер — исполнитель по умолчанию (дефолт delegate_task/spawn).</summary>
    public const string Worker = "worker";
}