namespace Shoggoth.Core.Slots;

/// <summary>
/// Нет свободного слота на endpoint дольше таймаута аренды (волна 2, P2-6):
/// насыщенный endpoint не должен вешать ходы навсегда.
/// </summary>
public sealed class SlotWaitTimeoutException : Exception
{
    public SlotWaitTimeoutException(string message) : base(message) { }
}