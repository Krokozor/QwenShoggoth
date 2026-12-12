using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tools;

/// <summary>Вид осиротевшей записи настроек (ROLE_TOOL_ACCESS §6).</summary>
public enum ToolOrphanKind
{
    /// <summary>Order-оверрайд тулзы, которой больше нет (config/tools-order.json).</summary>
    Order,

    /// <summary>Имя тулзы в AllowedTools профиля, которой больше нет.</summary>
    Allowed,

    /// <summary>Имя тулзы в DeniedTools профиля, которой больше нет.</summary>
    Denied,
}

/// <summary>
/// Осиротевшая запись настроек: ссылка на тулзу, которой нет в текущей модели
/// (реестр + терминальные тулзы). <see cref="ProfileId"/> заполнен для stance-записей
/// (Allowed/Denied), null — для order-оверрайдов (они глобальны).
/// </summary>
public sealed record ToolOrphan(string ToolName, ToolOrphanKind Kind, string? ProfileId);

/// <summary>
/// Детекция осиротевших записей настроек (ROLE_TOOL_ACCESS §6): ссылки на тулзы,
/// которых нет в текущей модели. Чистая функция — мутация (ручной flush) на хосте.
/// </summary>
public static class ToolOrphans
{
    /// <param name="orderOverrideKeys">Ключи order-оверрайдов (tools-order.json).</param>
    /// <param name="profiles">Профили для проверки AllowedTools/DeniedTools.</param>
    /// <param name="validToolNames">Имена тулз текущей модели (реестр + терминальные).</param>
    public static IReadOnlyList<ToolOrphan> Scan(
        IEnumerable<string> orderOverrideKeys,
        IEnumerable<AgentProfile> profiles,
        ISet<string> validToolNames)
    {
        var orphans = new List<ToolOrphan>();

        foreach (var key in orderOverrideKeys)
        {
            if (!validToolNames.Contains(key))
            {
                orphans.Add(new ToolOrphan(key, ToolOrphanKind.Order, null));
            }
        }

        foreach (var profile in profiles)
        {
            foreach (var tool in profile.AllowedTools)
            {
                if (!validToolNames.Contains(tool))
                {
                    orphans.Add(new ToolOrphan(tool, ToolOrphanKind.Allowed, profile.Id));
                }
            }

            foreach (var tool in profile.DeniedTools)
            {
                if (!validToolNames.Contains(tool))
                {
                    orphans.Add(new ToolOrphan(tool, ToolOrphanKind.Denied, profile.Id));
                }
            }
        }

        return orphans;
    }
}