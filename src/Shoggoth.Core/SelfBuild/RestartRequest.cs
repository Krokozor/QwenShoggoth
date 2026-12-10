using Shoggoth.Core.IO;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Запрос рестарта (QP handshake-паттерн): маркер-файл + выход с особым кодом.
/// Watchdog видит код 42 + маркер → запускает новую версию по pointer.
/// Вызывается только при квоте тишины (§17.1) — активной работы нет,
/// состояние персистентно (event-sourced), данные не теряются.
/// </summary>
public static class RestartRequest
{
    public const string MarkerFileName = "restart.request";

    public const int ExitCode = 42;

    public static void Request(string runDir)
    {
        AtomicFile.WriteAllText(
            Path.Combine(runDir, MarkerFileName),
            DateTimeOffset.UtcNow.ToString("O"));
        Environment.Exit(ExitCode);
    }
}