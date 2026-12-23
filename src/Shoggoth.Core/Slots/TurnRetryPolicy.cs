using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Slots;

/// <summary>
/// Критерии повторяемости хода (вынесено из AgentSupervisor: жизненный цикл
/// агента не должен знать семантику шлюза). Ход спрашивает «повторять ли?»,
/// а политика отвечает, зная разницу между общим пулом шлюза и адресной
/// отправкой. Чистая функция от (исключение, endpoint) — настройки не читает;
/// бюджет повторов живёт в TurnRetryBudget / RetryPolicySnapshot.
/// </summary>
public static class TurnRetryPolicy
{
    /// <summary>
    /// Адресные повторы выполняет диспетчер слотов. В общем пуле шлюза только
    /// all_slots_busy подтверждает отказ до назначения: обычный 429 может прийти
    /// уже от движка (задание принято — повтор означал бы двойную генерацию).
    /// Локальный таймаут слота предшествует POST, поэтому повтор безопасен.
    /// </summary>
    public static bool IsRetryable(Exception ex, ServerEndpoint endpoint)
    {
        if (ex is ServerListUnavailableException) return true; // список изменён до отправки
        if (endpoint.ExactRouting) return false;
        if (ex is SlotWaitTimeoutException) return true;
        if (ex is not LlmHttpStatusException status) return false;
        return endpoint.GatewayManaged
            ? status is { StatusCode: 429, GatewayBusyRetryAfter: not null }
            : !status.IsClientError;
    }
}