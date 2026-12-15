using System.Diagnostics;
using Shoggoth.Core.SelfBuild;

// Watchdog (DESIGN.md §17.4): надзиратель над харнессом. Запускает версию из
// pointer (run/current.txt), следит за выходом: exit 42 + маркер → новая версия;
// краш → перезапуск с бэкоффом; слишком много крашей подряд → сдаться.
//
// Использование: Shoggoth.Watchdog --run-dir <path> [--exe Shoggoth.Host.exe]
//              [--max-crashes 5] [--healthy-seconds 60]
string? runDir = null;
var exeName = "Shoggoth.Host.exe";
// Дефолты политики — в WatchdogLoop (единый источник правды): CLI передаёт
// только то, что явно указано в аргументах.
int? maxCrashes = null;
int? healthySeconds = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--run-dir" when i + 1 < args.Length:
            runDir = args[++i];
            break;
        case "--exe" when i + 1 < args.Length:
            exeName = args[++i];
            break;
        case "--max-crashes" when i + 1 < args.Length && int.TryParse(args[++i], out var parsedCrashes):
            maxCrashes = parsedCrashes;
            break;
        case "--healthy-seconds" when i + 1 < args.Length && int.TryParse(args[++i], out var parsedHealthy):
            healthySeconds = parsedHealthy;
            break;
    }
}

if (runDir is null)
{
    Console.Error.WriteLine(
        "Usage: Shoggoth.Watchdog --run-dir <path> [--exe Shoggoth.Host.exe] " +
        "[--max-crashes N] [--healthy-seconds N]");
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var loop = new WatchdogLoop(
    launch: async (exe, cancellationToken) =>
    {
        var startInfo = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
        };
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Не удалось запустить {exe}");
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Надзиратель останавливается: убиваем хост, чтобы не сиротил
            // (волна 2, P3-19). Ctrl+C обычно доходит до группы консольных
            // процессов, но внешний kill надзирателя — нет.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // уже мёртв / нет прав — не критично
            }

            throw;
        }

        return process.ExitCode;
    },
    runDir: Path.GetFullPath(runDir),
    exeName: exeName,
    maxConsecutiveCrashes: maxCrashes,
    healthyRun: healthySeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
    log: message => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}"));

return await loop.RunAsync(cts.Token);
