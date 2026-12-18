using Shoggoth.Core.IO;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Запрос рестарта (QP handshake-паттерн): маркер-файл + выход с особым кодом.
/// Watchdog видит код 42 + маркер → запускает новую версию по pointer.
/// Вызывается только при квоте тишины (§17.1) — активной работы нет,
/// состояние персистентно (event-sourced), данные не теряются.
///
/// D-9 (волна 4): вместо Environment.Exit(42) из потока запроса — событие
/// <see cref="Requested"/>. Хост подписывается на него, доводит штатную
/// остановку и выходит с кодом ExitCode. Если подписчиков нет (харнесс/тесты),
/// сохраняется старое поведение — жёсткий выход.
/// </summary>
public static class RestartRequest
{
    public const string MarkerFileName = "restart.request";

    public const int ExitCode = 42;

    /// <summary>
    /// Запрошен рестарт (маркер уже записан). Подписчик (хост) обязан остановить
    /// приложение и завершить процесс с кодом <see cref="ExitCode"/>.
    /// </summary>
    public static event Action? Requested;

    public static void Request(string runDir)
    {
        AtomicFile.WriteAllText(
            Path.Combine(runDir, MarkerFileName),
            DateTimeOffset.UtcNow.ToString("O"));

        if (Requested is null)
        {
            // Никто не слушает (харнесс, тесты) — старое поведение: жёсткий выход.
            Environment.Exit(ExitCode);
        }

        Requested();
    }

    // ── T-17: продолжение после рестарта ────────────────────────────────────
    // Агент, запросивший rebuild, продолжает работу после подъёма новой версии:
    // маркер-файл {runDir}/continue.request с agentId. Хост новой версии читает
    // его при старте и будит агента continue-turn'ом (история переживает
    // рестарт — модель получает разговор as-is и продолжает с того же места).

    public const string ContinueMarkerFileName = "continue.request";

    /// <summary>Записать «продолжить агента X после рестарта» (вызывает RebuildTool).</summary>
    public static void RequestContinue(string runDir, string agentId)
    {
        AtomicFile.WriteAllText(
            Path.Combine(runDir, ContinueMarkerFileName),
            agentId);
    }

    /// <summary>
    /// Прочитать и удалить маркер продолжения (вызывает хост новой версии при старте).
    /// Null — нечего продолжать.
    /// </summary>
    public static string? TakeContinueRequest(string runDir)
    {
        var path = Path.Combine(runDir, ContinueMarkerFileName);
        if (!File.Exists(path)) return null;
        try
        {
            var agentId = File.ReadAllText(path).Trim();
            File.Delete(path); // одноразовый
            return string.IsNullOrEmpty(agentId) ? null : agentId;
        }
        catch
        {
            try { File.Delete(path); } catch { /* best effort */ }
            return null;
        }
    }
}
