namespace Shoggoth.Core.Tools.Shell;

/// <summary>
/// Конвенция детекта мгновенного краша при запуске detach/pty (урок QP):
/// короткий поллинг в первые секунды после старта — опечатка в команде или
/// пути видна сразу, и агент получает ответ с хвостом лога, не дожидаясь
/// поллинга хоста. Общий для ShellTool и PtyTools: поведение двух тулз
/// запуска должно быть идентичным, значения не должны разъезжаться.
/// </summary>
internal static class CrashProbe
{
    /// <summary>Окно наблюдения после запуска (сколько ждём «мгновенного краша»).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    /// <summary>Интервал поллинга внутри окна.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
}