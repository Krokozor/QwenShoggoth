namespace Shoggoth.Core.Events;

/// <summary>
/// Изолированный вызов публичных событий (D-8, аудит волны 4). Исключение одного
/// подписчика не должно:
/// (a) ломать критический путь вызывающего (персистентность хода, мутации доски);
/// (b) лишать очереди остальных подписчиков — multicast-семантика delegate'ов
///     обрывает весь invocation list на первом броске.
/// </summary>
public static class SafeEvents
{
    public static void Invoke(Action? handler, Action<Exception>? onError = null)
    {
        if (handler is null)
        {
            return;
        }

        foreach (Action subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber();
            }
            catch (Exception ex)
            {
                ReportError(onError, ex);
            }
        }
    }

    public static void Invoke<TArg>(
        Action<TArg>? handler,
        TArg arg,
        Action<Exception>? onError = null)
    {
        if (handler is null)
        {
            return;
        }

        foreach (Action<TArg> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(arg);
            }
            catch (Exception ex)
            {
                ReportError(onError, ex);
            }
        }
    }

    public static void Invoke<TArg1, TArg2>(
        Action<TArg1, TArg2>? handler,
        TArg1 arg1,
        TArg2 arg2,
        Action<Exception>? onError = null)
    {
        if (handler is null)
        {
            return;
        }

        foreach (Action<TArg1, TArg2> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(arg1, arg2);
            }
            catch (Exception ex)
            {
                ReportError(onError, ex);
            }
        }
    }

    private static void ReportError(Action<Exception>? onError, Exception ex)
    {
        try
        {
            onError?.Invoke(ex);
        }
        catch
        {
            // Сам репортёр ошибок сломан — событие не должно бросать повторно.
        }
    }
}
