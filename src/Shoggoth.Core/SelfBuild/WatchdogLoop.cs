using System.Diagnostics;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Цикл ватчдога: запустить версию из pointer → дождаться выхода → решить по
/// <see cref="WatchdogPolicy"/> → повторить. Локер запускается через инъекцию
/// (тестируется фейковым локером без реальных процессов).
/// </summary>
public sealed class WatchdogLoop
{
    private readonly Func<string, CancellationToken, Task<int>> _launch;
    private readonly string _runDir;
    private readonly string _exeName;
    private readonly int _maxConsecutiveCrashes;
    private readonly TimeSpan _healthyRun;
    private readonly TimeSpan _restartDelay;
    private readonly Action<string>? _log;

    public WatchdogLoop(
        Func<string, CancellationToken, Task<int>> launch,
        string runDir,
        string exeName = "Shoggoth.Host.exe",
        int maxConsecutiveCrashes = 5,
        TimeSpan? healthyRun = null,
        TimeSpan? restartDelay = null,
        Action<string>? log = null)
    {
        _launch = launch;
        _runDir = runDir;
        _exeName = exeName;
        _maxConsecutiveCrashes = maxConsecutiveCrashes;
        _healthyRun = healthyRun ?? TimeSpan.FromSeconds(60);
        _restartDelay = restartDelay ?? TimeSpan.FromSeconds(2);
        _log = log;
    }

    /// <summary>0 — остановка по отмене; 1 — нечего запускать / сдался после крашей.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var consecutiveCrashes = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            string? version;
            try
            {
                version = VersionPointer.Read(_runDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Pointer временно недоступен (занят/блокировка) — не убивать
                // надзирателя, повторить через задержку.
                _log?.Invoke($"не удалось прочитать pointer: {ex.Message}");
                try
                {
                    await Task.Delay(_restartDelay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }

                continue;
            }

            if (version is null)
            {
                _log?.Invoke("current.txt не найден — запускать нечего");
                return 1;
            }

            var exe = Path.Combine(_runDir, version, _exeName);
            if (!File.Exists(exe))
            {
                _log?.Invoke($"exe не найден: {exe}");
                return 1;
            }

            var stopwatch = Stopwatch.StartNew();
            int exitCode;
            try
            {
                exitCode = await _launch(exe, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception ex)
            {
                // M-16: сбой запуска (битый exe, access denied, гонка с prune
                // между File.Exists и Process.Start) не должен убивать надзирателя
                // — иначе некому поднимать хост. Считаем крашем в рамках политики
                // (GiveUp после N подряд), а не роняем процесс.
                _log?.Invoke($"не удалось запустить {exe}: {ex.Message}");
                exitCode = -1;
            }

            stopwatch.Stop();
            consecutiveCrashes = stopwatch.Elapsed >= _healthyRun
                ? 0
                : consecutiveCrashes + 1;

            var markerPath = Path.Combine(_runDir, RestartRequest.MarkerFileName);
            var marker = File.Exists(markerPath);
            var action = WatchdogPolicy.Decide(exitCode, marker, consecutiveCrashes, _maxConsecutiveCrashes);
            _log?.Invoke($"exit={exitCode}, marker={marker}, crashes={consecutiveCrashes} → {action}");

            switch (action)
            {
                case WatchdogAction.GiveUp:
                    _log?.Invoke($"Сдался после {consecutiveCrashes} крашей подряд");
                    return 1;

                case WatchdogAction.RestartNewVersion:
                    try
                    {
                        File.Delete(markerPath);
                    }
                    catch
                    {
                        // best effort: маркер переживёт — следующий цикл увидит exit=0/crash
                    }

                    break; // цикл перечитает pointer (ребилд мог переключить версию)

                case WatchdogAction.RestartSameVersion:
                    await Task.Delay(_restartDelay, cancellationToken);
                    break;
            }
        }

        return 0;
    }
}