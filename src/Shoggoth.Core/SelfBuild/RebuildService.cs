using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Самосборка харнесса (DESIGN.md §17): квота тишины → Roslyn pre-check →
/// снапшот → publish в run/<id> → тест-гейт → pointer → журнал. При провале
/// pointer НЕ переключается (старая версия продолжает работать). Рестарт —
/// забота вызывающего (RestartRequest + watchdog).
/// </summary>
public sealed class RebuildService
{
    private readonly string _repoRoot;
    private readonly IProcessRunner _runner;
    private readonly AgentSupervisor? _supervisor;
    private readonly KanbanService? _kanban;
    private readonly RoslynOptions? _roslynOptions;
    private readonly RoslynService? _roslyn;
    private readonly SnapshotCopier _snapshots = new();
    private readonly SemaphoreSlim _rebuildLock = new(1, 1);

    public string RunDir { get; }

    /// <summary>
    /// Сколько версий и снапшотов хранить (старшие вычищаются после ребилда).
    /// </summary>
    public int KeepVersions { get; }

    /// <summary>
    /// Пауза перед повторным прогоном тест-гейта (порт QP: «retry run after
    /// 10 s — flaky fails once, real fails twice»). Один flaky-провал больше
    /// не блокирует деплой; два подряд — честный FailedTests. Ноль — без
    /// паузы (тесты).
    /// </summary>
    public TimeSpan TestRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Прогонять ли тест-гейт при пересборке. false — гейт пропускается
    /// (тумблер «🧪» в лаунчере): быстрая пересборка для тех, кто не меняет
    /// код, версия деплоится без проверки тестами (в журнале — TestsSkipped).
    /// По умолчанию true: тест-гейт защищает от деплоя сломанной версии.
    /// </summary>
    public bool RunTests { get; set; } = true;

    /// <summary>
    /// Прогресс-колбэк наблюдателя (лаунчер: статус-бар сборки и тест-гейта).
    /// Вызывается из потоков пула (чтение пайпов тест-гейта) — потребитель
    /// маршалит в свой контекст сам. null — наблюдателя нет (дефолт).
    /// </summary>
    public Action<RebuildProgress>? OnProgress { get; set; }

    /// <param name="supervisor">
    /// Для агентского ребилда: квота тишины проверяется по рантайму.
    /// null — ручной ребилд (лаунчер): человек решает, квота не проверяется.
    /// </param>
    /// <param name="keepVersions">Сколько версий/снапшотов хранить (старше — prune).</param>
    /// <param name="roslynOptions">
    /// Настройки Roslyn (config/roslyn.json): флаг <see cref="RoslynOptions.PreCheck"/>
    /// включает pre-check перед publish (ROSLYN.md волна 2, DESIGN.md §17.3).
    /// null/PreCheck=false — pre-check пропускается.
    /// </param>
    /// <param name="roslyn">
    /// Домашний инстанс RoslynService (солюшен харнесса) — на нём гоняется
    /// pre-check-диагностика. null — pre-check не запускается (даже при
    /// PreCheck=true: диагностика не имеет права ронять самосборку).
    /// </param>
    public RebuildService(
        string repoRoot,
        string runDir,
        IProcessRunner runner,
        AgentSupervisor? supervisor = null,
        KanbanService? kanban = null,
        int keepVersions = 5,
        RoslynOptions? roslynOptions = null,
        RoslynService? roslyn = null)
    {
        _repoRoot = Path.GetFullPath(repoRoot);
        RunDir = Path.GetFullPath(runDir);
        _runner = runner;
        _supervisor = supervisor;
        _kanban = kanban;
        _roslynOptions = roslynOptions;
        _roslyn = roslyn;
        KeepVersions = Math.Max(1, keepVersions);
        Directory.CreateDirectory(RunDir);
    }

    public async Task<RebuildResult> RebuildAsync(
        CancellationToken cancellationToken = default,
        AgentId? callerAgentId = null)
    {
        // Один ребилд за раз: параллельные publish/test/pointer-переключения
        // (агентский rebuild_harness + лаунчер/UI) перепутали бы версии.
        if (!await _rebuildLock.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return RebuildResult.Fail("Ребилд уже выполняется — дождитесь завершения");
        }

        try
        {
            var result = await RebuildCoreAsync(cancellationToken, callerAgentId);

            // Гигиена не зависит от исхода: неудачные сборки тоже оставляют каталоги.
            PruneOldArtifacts();
            return result;
        }
        finally
        {
            _rebuildLock.Release();
        }
    }

    /// <summary>
    /// Источник проверки квоты тишины (PROJECTS.md, мультипроектность): если
    /// задан — квота проверяется по возвращённым проектам (обычно один —
    /// АКТИВНЫЙ: «цифровой коммунизм», чужие воркспейсы не блокируют ребилд);
    /// иначе откат на supervisor/kanban (один проект); оба пусты — ручной
    /// ребилд (квота не применяется).
    /// </summary>
    public Func<IReadOnlyList<(AgentSupervisor Supervisor, KanbanService Kanban)>>? QuotaSource { get; set; }

    /// <summary>
    /// Перепроверка квоты тишины перед рестартом (волна 2, P2-7): квота
    /// проверяется в начале ребилда, а до рестарта проходят минуты
    /// (publish+test) — за это время могло прийти сообщение и стартовать ход.
    /// Для ручного ребилда (источник не задан) квота не применяется.
    /// </summary>
    public GateResult CheckQuietQuota(AgentId? callerAgentId = null) => CheckQuota(callerAgentId);

    private GateResult CheckQuota(AgentId? callerAgentId = null)
    {
        if (QuotaSource is { } source)
        {
            foreach (var (supervisor, kanban) in source())
            {
                var gate = RebuildGate.Check(supervisor, kanban, callerAgentId);
                if (!gate.Ok)
                {
                    return gate;
                }
            }

            return new GateResult(true, "все проекты тихие");
        }

        return _supervisor is not null && _kanban is not null
            ? RebuildGate.Check(_supervisor, _kanban, callerAgentId)
            : new GateResult(true, "ручной ребилд — квота не применяется");
    }

    private async Task<RebuildResult> RebuildCoreAsync(
        CancellationToken cancellationToken,
        AgentId? callerAgentId = null)
    {
        // 1. Квота тишины (§17.1) — только для агентского ребилда
        // (QuotaSource задан — по всем проектам; иначе supervisor/kanban).
        if (QuotaSource is not null || (_supervisor is not null && _kanban is not null))
        {
            var gate = CheckQuota(callerAgentId);
            if (!gate.Ok)
            {
                Journal("-", BuildStatus.FailedGate);
                Notify(new RebuildProgress(RebuildStage.Failed, gate.Reason));
                return RebuildResult.Fail(gate.Reason);
            }
        }

        // 2. Roslyn pre-check (ROSLYN.md волна 2, DESIGN.md §17.3): диагностика
        //    домашнего солюшена ДО дорогого publish — секунды на тёплом workspace
        //    вместо минут dotnet publish, точные file:line вместо шума сборки.
        //    Best-effort (принцип волны 1): таймаут/сбой диагностики НЕ блокируют
        //    ребилд — publish сам является гейтом; блокируем только найденные
        //    ошибки компиляции (иначе агент деплоил бы заведомо сломанную версию).
        if (_roslynOptions is { Enabled: true, PreCheck: true } && _roslyn is not null)
        {
            Notify(new RebuildProgress(RebuildStage.PreCheck, "Roslyn-диагностика домашнего солюшена"));
            var preCheckErrors = await RoslynDiagnostics.CollectErrorsAsync(
                _roslyn, _roslynOptions.TimeoutSeconds, cancellationToken);
            if (preCheckErrors is not null)
            {
                Journal("-", BuildStatus.FailedPreCheck);
                Notify(new RebuildProgress(RebuildStage.Failed, "pre-check: ошибки компиляции"));
                return RebuildResult.Fail(
                    $"Pre-check не пройден — ошибки компиляции (publish не запускался):\n{Tail(preCheckErrors, 40)}");
            }
        }

        // 3. Версия: timestamp+hex (коллизия в одну секунду невозможна).
        var versionId = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        var versionDir = Path.Combine(RunDir, versionId);

        // 4. Снапшот (точка возврата).
        Notify(new RebuildProgress(RebuildStage.Snapshot, "снапшот дерева исходников"));
        try
        {
            _snapshots.Snapshot(_repoRoot, Path.Combine(RunDir, "snapshots", versionId));
        }
        catch (Exception ex)
        {
            Notify(new RebuildProgress(RebuildStage.Failed, $"снапшот не удался: {ex.Message}"));
            return RebuildResult.Fail($"Снапшот не удался: {ex.Message}");
        }

        // 5. Сборка (publish в run/<id>).
        Notify(new RebuildProgress(RebuildStage.Build, $"dotnet publish → run/{versionId}"));
        var build = await _runner.RunAsync(
            "dotnet",
            ["publish", "src/Shoggoth.Host/Shoggoth.Host.csproj", "-c", "Release", "-o", versionDir],
            _repoRoot, cancellationToken, timeoutSeconds: 600);
        if (!build.Success)
        {
            Journal(versionId, BuildStatus.FailedBuild);
            Notify(new RebuildProgress(RebuildStage.Failed, "сборка не удалась"));
            return RebuildResult.Fail($"Сборка не удалась:\n{Tail(build.Output + "\n" + build.Error)}");
        }

        // 6. Тест-гейт: не деплоим версию, не прошедшую тесты.
        //    RunTests=false (тумблер «🧪» в лаунчере) — гейт пропускается:
        //    версия деплоится без проверки тестами.
        var flaky = false;
        if (RunTests)
        {
            var tests = await RunTestGateAsync(cancellationToken, attempt: 1);
            if (!tests.Success)
            {
                // Flaky-страховка (порт QP SelfBuildService): один повторный прогон
                // после паузы — flaky падает однажды, реальный — дважды.
                Console.Error.WriteLine(
                    "[rebuild] тест-гейт не пройден — повторный прогон (flaky?)");
                if (TestRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(TestRetryDelay, cancellationToken);
                }

                tests = await RunTestGateAsync(cancellationToken, attempt: 2);
                flaky = tests.Success;
            }

            if (!tests.Success)
            {
                Journal(versionId, BuildStatus.FailedTests);
                Notify(new RebuildProgress(RebuildStage.Failed, "тест-гейт не пройден"));
                return RebuildResult.Fail(
                    $"Тест-гейт не пройден — версия {versionId} не задеплоен:\n{Tail(tests.Output + "\n" + tests.Error)}");
            }
        }
        else
        {
            Notify(new RebuildProgress(RebuildStage.TestGate, "пропущен — тесты выключены"));
        }

        // 7. Pointer + журнал.
        Notify(new RebuildProgress(RebuildStage.Deploy, $"run/{versionId}"));
        VersionPointer.Write(RunDir, versionId);
        Journal(versionId, BuildStatus.Deployed, testsSkipped: !RunTests);
        Notify(new RebuildProgress(RebuildStage.Done, versionId));
        return flaky
            ? RebuildResult.Ok(versionId, "тест-гейт прошёл с повторного прогона (первый — flaky)")
            : RebuildResult.Ok(versionId);
    }

    /// <summary>
    /// Прогон тест-гейта со стримом вывода: счётчики dotnet test копятся в
    /// <see cref="TestGateTracker"/> и уходят наблюдателю (лаунчер — статус-бар
    /// прохождения тестов). attempt — 1 или 2 (flaky-повтор).
    /// </summary>
    private Task<ProcessResult> RunTestGateAsync(CancellationToken cancellationToken, int attempt)
    {
        var tracker = new TestGateTracker();
        var stage = attempt == 1 ? RebuildStage.TestGate : RebuildStage.TestRetry;
        var label = attempt == 1 ? "прогон 1/2" : "прогон 2/2 (flaky?)";
        Notify(new RebuildProgress(stage, label));

        return _runner.RunAsync(
            "dotnet",
            ["test", "Shoggoth.slnx", "-c", "Release"],
            _repoRoot, cancellationToken, timeoutSeconds: 900,
            onOutputLine: line =>
            {
                if (tracker.Feed(line))
                {
                    Notify(new RebuildProgress(
                        stage, label,
                        Passed: tracker.Passed,
                        Failed: tracker.Failed,
                        Skipped: tracker.Skipped,
                        Total: tracker.Total,
                        AssembliesDone: tracker.AssembliesDone));
                }
            });
    }

    private void Notify(RebuildProgress progress) => OnProgress?.Invoke(progress);

    private void Journal(string versionId, BuildStatus status, bool testsSkipped = false) =>
        BuildJournal.Append(RunDir, new BuildJournalEntry
        {
            Id = versionId,
            Status = status,
            TestsSkipped = testsSkipped,
        });

    /// <summary>
    /// Вычистка старых версий и снапшотов (P2-гигиена): храним последние
    /// KeepVersions + версию, на которую указывает pointer. Id версии начинается
    /// с таймстампа — лексикографический порядок равен хронологическому.
    /// Ошибки удаления (файл занят старой работающей версией) терпимы —
    /// следующая чистка повторит.
    /// </summary>
    private void PruneOldArtifacts()
    {
        string? active;
        string? lastGood;
        try
        {
            active = VersionPointer.Read(RunDir);
            lastGood = LastGoodPointer.Read(RunDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pointer недоступен (занят/блокировка) — не чистим ничего,
            // следующая чистка повторит (волна 2, P3-21).
            return;
        }

        var versions = Directory.EnumerateDirectories(RunDir)
            .Select(d => Path.GetFileName(d)!)
            .Where(n => IsVersionDirName(n))
            .Where(name => (active is null || name != active)
                        && (lastGood is null || name != lastGood)) // откат должен быть чем откатывать
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        foreach (var name in versions.Take(Math.Max(0, versions.Count - KeepVersions)))
        {
            TryDeleteDirectory(Path.Combine(RunDir, name));
        }

        var snapshotsDir = Path.Combine(RunDir, "snapshots");
        if (!Directory.Exists(snapshotsDir))
        {
            return;
        }

        var snapshots = Directory.EnumerateDirectories(snapshotsDir)
            .Select(d => Path.GetFileName(d)!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        foreach (var name in snapshots.Take(Math.Max(0, snapshots.Count - KeepVersions)))
        {
            TryDeleteDirectory(Path.Combine(snapshotsDir, name));
        }
    }

    /// <summary>
    /// Каталог версии: run/<yyyyMMdd-HHmmss>-<8hex> (формат RebuildService).
    /// Строгий формат нужен prune'у: в run/ лежат и другие каталоги
    /// (snapshots/) — вычищать можно только настоящие версии.
    /// </summary>
    private static bool IsVersionDirName(string name) =>
        name.Length == 24
        && name[8] == '-' && name[15] == '-'
        && name[..8].All(char.IsDigit)
        && name[9..15].All(char.IsDigit)
        && name[16..].All(Uri.IsHexDigit);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Каталог занят (старая версия ещё работает) — пропускаем.
        }
    }

    private static string Tail(string text, int lines = 25)
    {
        var all = text.Split('\n');
        return string.Join('\n', all.TakeLast(lines));
    }
}

public sealed record RebuildResult(bool Success, string? VersionId, string Message)
{
    public static RebuildResult Ok(string versionId, string? note = null) =>
        new(true, versionId,
            note is null ? $"Версия {versionId} задеплоена" : $"Версия {versionId} задеплоена. {note}");

    public static RebuildResult Fail(string message) => new(false, null, message);
}