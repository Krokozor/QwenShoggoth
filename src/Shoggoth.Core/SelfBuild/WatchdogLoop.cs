using System.Diagnostics;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Цикл ватчдога: запустить версию из pointer → дождаться выхода → решить по
/// <see cref="WatchdogPolicy"/> → повторить. Локер запускается через инъекцию
/// (тестируется фейковым локером без реальных процессов).
///
/// Стабильные версии (QP SwapService-паттерн): прогон дольше healthyRun делает
/// версию «последней стабильной» (<see cref="LastGoodPointer"/>). Если текущая
/// версия крашится в цикле (GiveUp), pointer откатывается на последнюю стабильную
/// и та запускается — сломанный билд заменяется рабочим, а не «кладём и зовём
/// человека» (человека зовём, только если откатываться некуда или сломался сам
/// откат).
/// </summary>
public sealed class WatchdogLoop
{
    /// <summary>
    /// Дефолты политики надзирателя — единый источник правды: CLI
    /// (Shoggoth.Watchdog) и тесты передают только явные оверрайды.
    /// </summary>
    public const int DefaultMaxConsecutiveCrashes = 5;
    public static readonly TimeSpan DefaultHealthyRun = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultRestartDelay = TimeSpan.FromSeconds(2);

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
        int? maxConsecutiveCrashes = null,
        TimeSpan? healthyRun = null,
        TimeSpan? restartDelay = null,
        Action<string>? log = null)
    {
        _launch = launch;
        _runDir = runDir;
        _exeName = exeName;
        _maxConsecutiveCrashes = maxConsecutiveCrashes ?? DefaultMaxConsecutiveCrashes;
        _healthyRun = healthyRun ?? DefaultHealthyRun;
        _restartDelay = restartDelay ?? DefaultRestartDelay;
        _log = log;
    }

    /// <summary>0 — остановка по отмене; 1 — нечего запускать / сдался после крашей.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var consecutiveCrashes = 0;
        var lastGood = ReadLastGood();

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

            // Defense-in-depth: имя версии — путь внутри run/. Битый/
            // подменённый pointer не должен вести к запуску чужого exe
            // (path traversal через имя версии).
            if (!IsSafePathComponent(version))
            {
                _log?.Invoke($"небезопасный id версии в pointer: {version}");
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
            var healthy = stopwatch.Elapsed >= _healthyRun;
            consecutiveCrashes = healthy ? 0 : consecutiveCrashes + 1;

            // Прогон дольше healthyRun — доказательство, что версия стартует и
            // работает: фиксируем её последней стабильной (переживает рестарт
            // надзирателя — файл в run/).
            if (healthy && lastGood != version)
            {
                lastGood = version;
                try
                {
                    LastGoodPointer.Write(_runDir, version);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Invoke($"не удалось записать {LastGoodPointer.FileName}: {ex.Message}");
                }
            }

            var markerPath = Path.Combine(_runDir, RestartRequest.MarkerFileName);
            var marker = File.Exists(markerPath);
            var action = WatchdogPolicy.Decide(exitCode, marker, consecutiveCrashes, _maxConsecutiveCrashes);
            _log?.Invoke($"exit={exitCode}, marker={marker}, crashes={consecutiveCrashes} → {action}");

            switch (action)
            {
                case WatchdogAction.GiveUp:
                    // Откат (QP SwapService): если есть последняя стабильная и она
                    // отлична от сломанной — возвращаем pointer на неё и продолжаем
                    // с ней. Откатываться некуда (или это сама «стабильная») —
                    // сдаёмся и зовём человека.
                    if (lastGood is not null && lastGood != version)
                    {
                        _log?.Invoke(
                            $"Краш-цикл — откат pointer'а на стабильную {lastGood} (сломана {version})");
                        try
                        {
                            VersionPointer.Write(_runDir, lastGood);
                            consecutiveCrashes = 0;
                            break; // цикл перечитает pointer и поднимет стабильную
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _log?.Invoke($"не удалось записать pointer при откате: {ex.Message}");
                        }
                    }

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

    /// <summary>
    /// Имя версии безопасно как путь внутри run/: не пустое, не «.»/«..»,
    /// без разделителей пути и без «:» (иначе Path.Combine уводил бы за
    /// пределы run/: «C:evil» — drive-relative имя, Combine считает его
    /// корнем и возвращает ЦЕЛИКОМ его; легитимные версии — «&lt;дата&gt;-&lt;hex&gt;»,
    /// «:» в них не встречается и в именах файлов Windows недопустим).
    /// </summary>
    private static bool IsSafePathComponent(string value) =>
        value.Length > 0
        && value is not "." and not ".."
        && !value.Contains('/')
        && !value.Contains('\\')
        && !value.Contains(':');

    /// <summary>
    /// Последняя стабильная версия (null — нет/нечитаема). Чтение best-effort:
    /// битый файл не должен мешать надзирателю стартовать.
    /// </summary>
    private string? ReadLastGood()
    {
        try
        {
            return LastGoodPointer.Read(_runDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"не удалось прочитать {LastGoodPointer.FileName}: {ex.Message}");
            return null;
        }
    }
}