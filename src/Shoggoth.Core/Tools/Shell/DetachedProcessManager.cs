using System.Diagnostics;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.IO;

namespace Shoggoth.Core.Tools.Shell;

/// <summary>Событие выхода detach-процесса (для уведомления агента).</summary>
public sealed record DetachedExit(
    AgentId AgentId,
    int Pid,
    string Command,
    int ExitCode,
    string LogPath,
    DateTimeOffset StartedAt,
    DateTimeOffset ExitedAt);

/// <summary>Записанный detach-процесс (для action=list).</summary>
public sealed record DetachedProcessInfo(
    AgentId AgentId,
    int Pid,
    string Command,
    string LogPath,
    DateTimeOffset StartedAt);

/// <summary>
/// Запись реестра для UI (страница «Процессы»): живой процесс ИЛИ недавно
/// вышедший с кодом возврата. В отличие от <see cref="DetachedProcessInfo"/>
/// (только живые, action=list тулзы) — показывает историю запусков агента.
/// </summary>
public sealed record DetachedProcessRecord(
    AgentId AgentId,
    int Pid,
    string Command,
    string LogPath,
    DateTimeOffset StartedAt,
    bool Alive,
    int? ExitCode,
    DateTimeOffset? ExitedAt);

/// <summary>
/// Реестр detach-процессов агентов (порт DetachManager QP): pid → команда → лог.
/// Поллинг выходов (Host-сервис) → батч-колбэк OnExit → wake агента.
///
/// Отличия от QP сознательные:
/// - трекинг и логи пер-агент, не пер-сессию (у Shoggoth агент = сессия);
/// - нет state-анонсера (у нас нет state-блока): событие идёт в inbox + wake;
/// - батч-уведомления: все выходы одного цикла поллинга приходят ОДНИМ вызовом
///   OnExit (QP копил до 5 событий в pendingExits — та же идея).
///
/// Персист (порт QP processes.json): записи живут в каталоге данных агента
/// (detach/processes.json) и переживают рестарт хоста. LoadAgent (Host зовёт
/// для каждой восстановленной сессии) перерегистрирует выживших — уведомления
/// о выходе продолжают работать; смерти во время простоя репортятся через OnExit.
/// Известное ограничение (как и в QP): живость проверяется по pid, переиспользование
/// pid после рестарта не детектируется.
/// </summary>
public sealed class DetachedProcessManager
{
    /// <summary>
    /// Лимиты — мутабельный синглтон (config/tools.json → Shell.MaxDetachedRecords);
    /// null (тесты, изолированная сборка) — дефолт класса. Читается при вытеснении,
    /// правка из UI действует немедленно.
    /// </summary>
    private readonly ToolLimitsOptions? _limits;

    public DetachedProcessManager(ToolLimitsOptions? limits = null) => _limits = limits;

    /// <summary>Потолок записей на агента (QP MaxRecords): вытесняем старые.</summary>
    private int MaxRecords => _limits?.Shell.MaxDetachedRecords ?? 50;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly List<Entry> _tracked = [];
    private readonly Dictionary<AgentId, List<ProcessRecord>> _records = [];
    private readonly HashSet<AgentId> _loaded = [];

    private sealed record Entry(
        AgentId AgentId,
        int Pid,
        string Command,
        string LogPath,
        DateTimeOffset StartedAt,
        Process? Process);

    /// <summary>Персистентная запись detach-процесса (detach/processes.json).</summary>
    private sealed class ProcessRecord
    {
        public int Pid { get; set; }

        public string Command { get; set; } = "";

        public string LogPath { get; set; } = "";

        public DateTimeOffset StartedAt { get; set; }

        public bool Alive { get; set; } = true;

        public int? ExitCode { get; set; }

        public DateTimeOffset? ExitedAt { get; set; }
    }

    /// <summary>
    /// Колбэк выхода (Host wires: supervisor.Send + wake). Вызывается ВНЕ лока,
    /// вне потока поллинга — обработчик сам решает, как уведомлять. Батч: все
    /// выходы одного цикла поллинга/загрузки приходят одним вызовом.
    /// </summary>
    public Action<IReadOnlyList<DetachedExit>>? OnExit { get; set; }

    /// <summary>
    /// Ошибки колбэка OnExit (W5-6, волна 5): раньше глушились пустым catch —
    /// сбой уведомления исчезал бесследно. Host wires в логирование.
    /// </summary>
    public Action<string>? OnError { get; set; }

    /// <summary>
    /// Новый detach-процесс заспавнен (Host wires: визуальная связь агент→процесс
    /// в графе /workspace — ребро-поток «агент запустил эту консоль»). Вызывается
    /// ВНЕ лока Track (как OnExit), поэтому обработчик не может заблокировать
    /// трекинг. Ошибка колбэка глушится внутри Track — визуализация не роняет
    /// учёт процессов.
    /// </summary>
    public Action<AgentId, int, string>? OnSpawn { get; set; }

    /// <summary>
    /// Путь к processes.json агента (Host wires через IAgentStore.ResolveAgentPath).
    /// Null — персист выключен (тесты/прямой запуск): трекинг только в памяти.
    /// </summary>
    public Func<AgentId, string?>? ResolveRecordsPath { get; set; }

    /// <summary>
    /// Записать detach-процесс. process — если он у нас на руках (shell detach):
    /// точный ExitCode. process=null (PTY: хендл Win32, не .NET Process; либо
    /// re-track после рестарта) — живость по pid, ExitCode будет -1.
    /// </summary>
    public void Track(AgentId agentId, int pid, string command, string logPath, Process? process = null)
    {
        lock (_gate)
        {
            EnsureLoadedLocked(agentId);
            var now = DateTimeOffset.UtcNow;
            _tracked.Add(new Entry(agentId, pid, command, logPath, now, process));

            var records = RecordsLocked(agentId);
            var existing = records.Find(r => r.Pid == pid);
            if (existing is not null)
            {
                // pid перезанован новым процессом — оживляем запись.
                existing.Command = command;
                existing.LogPath = logPath;
                existing.StartedAt = now;
                existing.Alive = true;
                existing.ExitCode = null;
                existing.ExitedAt = null;
            }
            else
            {
                records.Add(new ProcessRecord
                {
                    Pid = pid,
                    Command = command,
                    LogPath = logPath,
                    StartedAt = now,
                });
            }

            PruneLocked(records);
            PersistLocked(agentId);
        }

        // OnSpawn — вне лока (как OnExit): Host вешает визуальную связь
        // агент→процесс. Ошибка колбэка не должна ронять трекинг.
        try
        {
            OnSpawn?.Invoke(agentId, pid, command);
        }
        catch
        {
            // Визуализация не критична — глушим.
        }
    }

    /// <summary>
    /// Загрузить реестр агента после рестарта хоста (Host зовёт для каждой
    /// восстановленной сессии): выжившие перерегистрируются (уведомления о
    /// выходе продолжают работать), смерти во время простоя репортятся через
    /// OnExit. Идемпотентно.
    /// </summary>
    public void LoadAgent(AgentId agentId)
    {
        List<DetachedExit> downtime;
        lock (_gate)
        {
            downtime = EnsureLoadedLocked(agentId);
        }

        if (downtime.Count > 0)
        {
            FireOnExit(downtime);
        }
    }

    /// <summary>Процессы агента (action=list в тулзе).</summary>
    public IReadOnlyList<DetachedProcessInfo> List(AgentId agentId)
    {
        lock (_gate)
        {
            return _tracked
                .Where(t => t.AgentId.Equals(agentId))
                .Select(t => new DetachedProcessInfo(t.AgentId, t.Pid, t.Command, t.LogPath, t.StartedAt))
                .ToList();
        }
    }

    /// <summary>
    /// Все записи агента (живые + вышедшие), свежее — выше: для страницы UI.
    /// Догружает processes.json лениво (идемпотентно; на старте хоста реестры
    /// уже загружены через <see cref="LoadAgent"/>).
    /// </summary>
    public IReadOnlyList<DetachedProcessRecord> ListRecords(AgentId agentId)
    {
        lock (_gate)
        {
            EnsureLoadedLocked(agentId);
            return RecordsLocked(agentId)
                .OrderByDescending(r => r.StartedAt)
                .Select(r => new DetachedProcessRecord(
                    agentId, r.Pid, r.Command, r.LogPath, r.StartedAt,
                    r.Alive, r.ExitCode, r.ExitedAt))
                .ToList();
        }
    }

    /// <summary>
    /// Убить процесс (дерево) по кнопке UI. Выход подхватит поллинг хоста —
    /// агент получит уведомление (честность: процесс не исчезает молча).
    /// Возвращает false, если процесс уже мёртв, не трекится или отказан доступ.
    /// </summary>
    public bool Kill(AgentId agentId, int pid)
    {
        Entry? entry;
        lock (_gate)
        {
            entry = _tracked.Find(t => t.AgentId.Equals(agentId) && t.Pid == pid);
        }

        // Записи нет — процесс уже не трекится (мёртв, поллинг пометит его).
        // Пилотироваться по pid НЕЛЬЗЯ: ОС могла перезанять его чужому процессу.
        if (entry is null)
        {
            return false;
        }

        return KillEntry(entry);
    }

    /// <summary>
    /// Убить все detach/PTY-процессы агента пакетно (удаление проекта:
    /// ProjectRegistry.DeleteAsync зовёт хук контейнера перед удалением
    /// каталогов). В отличие от <see cref="Kill"/> (кнопка UI, один pid,
    /// выход через поллинг) — записи снимаются с трекинга и помечаются мёртвыми
    /// СРАЗУ, без OnExit-уведомления: проект удаляется, уведомление агенту
    /// бессмысленно, а поллинг после удаления слал бы «системные» нотификации
    /// о процессах несуществующего проекта. Возвращает число убитых процессов
    /// (0 — грейс-ожидание освобождения хендлов вызывающему не нужно).
    /// </summary>
    public int KillAgent(AgentId agentId)
    {
        List<Entry> victims;
        lock (_gate)
        {
            victims = [];
            for (var i = _tracked.Count - 1; i >= 0; i--)
            {
                if (_tracked[i].AgentId.Equals(agentId))
                {
                    victims.Add(_tracked[i]);
                    _tracked.RemoveAt(i);
                }
            }

            foreach (var entry in victims)
            {
                MarkRecordDeadLocked(agentId, entry.Pid, -1);
            }

            if (victims.Count > 0)
            {
                PersistLocked(agentId);
            }
        }

        // Kill — вне лока: process.Kill дерево быстрый, но пилотирование по
        // pid (probe.StartTime) под локом реестра не нужно.
        var killed = 0;
        foreach (var entry in victims)
        {
            if (KillEntry(entry))
            {
                killed++;
            }

            DisposeQuietly(entry.Process);
        }

        return killed;
    }

    /// <summary>
    /// Убить один трекящийся процесс (дерево). Хендл Process — точный kill;
    /// без хендла (PTY: Win32-хендл; re-track после рестарта) — по pid со
    /// сверкой времени старта (защита от PID-reuse).
    /// </summary>
    private static bool KillEntry(Entry entry)
    {
        if (entry.Process is { } process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                return true;
            }
            catch (Exception)
            {
                // Уже мёртв — по pid не пилотируемся (защита от PID-reuse).
                return false;
            }
        }

        try
        {
            using var probe = Process.GetProcessById(entry.Pid);
            if (IsPidRecycled(probe, entry.StartedAt))
            {
                return false;
            }

            probe.Kill(entireProcessTree: true);
            return true;
        }
        catch (ArgumentException)
        {
            return false; // процесса нет — уже мёртв.
        }
        catch (Exception)
        {
            return false; // отказ доступа и пр.
        }
    }

    /// <summary>
    /// Защита от PID-reuse: трекящийся процесс родился около
    /// <paramref name="trackedStartedAt"/>; если процесс по pid стартовал
    /// заметно позже — pid перезанят ОС чужому процессу, не убиваем его.
    /// Допуск 30 с: время старта читается с погрешностью часов, а перезанятый
    /// pid всегда принадлежит процессу, родившемуся после смерти исходного.
    /// </summary>
    private static bool IsPidRecycled(Process probe, DateTimeOffset trackedStartedAt)
    {
        try
        {
            var started = new DateTimeOffset(probe.StartTime.ToUniversalTime(), TimeSpan.Zero);
            return started > trackedStartedAt.AddSeconds(30);
        }
        catch (Exception)
        {
            // Время старта не читается — доверяем записи (убиваем).
            return false;
        }
    }

    /// <summary>
    /// Убрать процесс из трекинга БЕЗ уведомления (вызывающий уже отчитался
    /// перед агенту): иначе поллинг хоста шлёт лишнее «процесс завершился»
    /// поверх ответа тулзы. Запись в processes.json помечается мёртвой.
    /// </summary>
    public void Forget(AgentId agentId, int pid, int exitCode)
    {
        lock (_gate)
        {
            for (var i = _tracked.Count - 1; i >= 0; i--)
            {
                if (!_tracked[i].AgentId.Equals(agentId) || _tracked[i].Pid != pid)
                {
                    continue;
                }

                var entry = _tracked[i];
                _tracked.RemoveAt(i);
                DisposeQuietly(entry.Process);
            }

            MarkRecordDeadLocked(agentId, pid, exitCode);
        }
    }

    /// <summary>
    /// Проверить выходы: мёртвые — из реестра, все выходы цикла — ОДНИМ вызовом
    /// OnExit. Вызывается фоновым сервисом Host (период поллинга).
    /// </summary>
    public void PollExits()
    {
        List<DetachedExit> exits;
        lock (_gate)
        {
            exits = [];
            for (var i = _tracked.Count - 1; i >= 0; i--)
            {
                var entry = _tracked[i];
                if (!CheckExited(entry, out var exitCode))
                {
                    continue;
                }

                _tracked.RemoveAt(i);

                // W5-6: освободить безопасный хендл Process сразу (не ждать GC).
                DisposeQuietly(entry.Process);

                MarkRecordDeadLocked(entry.AgentId, entry.Pid, exitCode);
                exits.Add(new DetachedExit(
                    entry.AgentId, entry.Pid, entry.Command, exitCode,
                    entry.LogPath, entry.StartedAt, DateTimeOffset.UtcNow));
            }
        }

        if (exits.Count > 0)
        {
            FireOnExit(exits);
        }
    }

    private List<ProcessRecord> RecordsLocked(AgentId agentId)
    {
        if (!_records.TryGetValue(agentId, out var records))
        {
            records = [];
            _records[agentId] = records;
        }

        return records;
    }

    /// <summary>
    /// Ленивая загрузка реестра агента (один раз): прочитать processes.json,
    /// перерегистрировать выживших, пометить смерти простоя. Битый файл —
    /// с чистого листа (логи на диске остаются). Возвращает смерти простоя
    /// (для LoadAgent; Track их игнорирует — к моменту работы агента реестр
    /// уже загружен на старте хоста).
    /// </summary>
    private List<DetachedExit> EnsureLoadedLocked(AgentId agentId)
    {
        if (!_loaded.Add(agentId))
        {
            return [];
        }

        var path = ResolveRecordsPath?.Invoke(agentId);
        if (path is null)
        {
            return [];
        }

        List<ProcessRecord>? loaded;
        try
        {
            loaded = File.Exists(path)
                ? JsonSerializer.Deserialize<List<ProcessRecord>>(File.ReadAllText(path))
                : [];
        }
        catch (Exception)
        {
            // Нечитаемый/битый файл — начинаем с чистого листа.
            loaded = [];
        }

        var records = RecordsLocked(agentId);
        var downtime = new List<DetachedExit>();
        var now = DateTimeOffset.UtcNow;
        foreach (var record in loaded ?? [])
        {
            records.Add(record);
            if (!record.Alive)
            {
                continue;
            }

            if (IsPidAlive(record.Pid))
            {
                // Re-track выжившего: после рестарта уведомления о выходе
                // продолжают работать. Хендла Process нет (живость по pid).
                _tracked.Add(new Entry(
                    agentId, record.Pid, record.Command, record.LogPath, record.StartedAt, null));
                continue;
            }

            record.Alive = false;
            record.ExitedAt ??= now;
            record.ExitCode ??= -1; // код давно умершего процесса недоступен
            downtime.Add(new DetachedExit(
                agentId, record.Pid, record.Command, record.ExitCode.Value,
                record.LogPath, record.StartedAt, record.ExitedAt.Value));
        }

        PruneLocked(records);
        PersistLocked(agentId);
        return downtime;
    }

    private void MarkRecordDeadLocked(AgentId agentId, int pid, int exitCode)
    {
        if (!_records.TryGetValue(agentId, out var records))
        {
            return;
        }

        var record = records.Find(r => r.Pid == pid && r.Alive);
        if (record is null)
        {
            return;
        }

        record.Alive = false;
        record.ExitCode = exitCode;
        record.ExitedAt = DateTimeOffset.UtcNow;
        PersistLocked(agentId);
    }

    /// <summary>Потолок записей: вытесняем старые (сначала мёртвые, потом живые).</summary>
    private void PruneLocked(List<ProcessRecord> records)
    {
        if (records.Count <= MaxRecords)
        {
            return;
        }

        var kept = records
            .OrderByDescending(r => r.Alive)
            .ThenByDescending(r => r.StartedAt)
            .Take(MaxRecords)
            .ToList();
        records.Clear();
        records.AddRange(kept);
    }

    private void PersistLocked(AgentId agentId)
    {
        var path = ResolveRecordsPath?.Invoke(agentId);
        if (path is null)
        {
            return;
        }

        if (!_records.TryGetValue(agentId, out var records)
            || (records.Count == 0 && !File.Exists(path)))
        {
            return;
        }

        try
        {
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(records, JsonOptions));
        }
        catch (Exception ex)
        {
            // Персист best-effort: в-памяти состояние первично. Но и молча не теряем (культура W5-6).
            ReportError($"DetachedProcessManager: не удалось сохранить {path}: {ex.Message}");
        }
    }

    private static bool CheckExited(Entry entry, out int exitCode)
    {
        exitCode = -1;
        try
        {
            if (entry.Process is not null)
            {
                if (!entry.Process.HasExited)
                {
                    return false;
                }

                try
                {
                    exitCode = entry.Process.ExitCode;
                }
                catch (Exception)
                {
                    // ExitCode уже недоступен.
                }

                return true;
            }

            // PTY-путь / re-track после рестарта: .NET Process-объекта нет — живость по pid.
            using var probe = Process.GetProcessById(entry.Pid);
            if (!probe.HasExited)
            {
                return false;
            }

            try
            {
                exitCode = probe.ExitCode;
            }
            catch (Exception)
            {
                // Процесс уже забыт ОС.
            }

            return true;
        }
        catch (ArgumentException)
        {
            // Pid не найден — процесс мёртв (или давно).
            return true;
        }
        catch (Exception)
        {
            // Хендл недоступен — считаем вышедшим.
            return true;
        }
    }

    private static bool IsPidAlive(int pid)
    {
        try
        {
            using var probe = Process.GetProcessById(pid);
            return !probe.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void FireOnExit(IReadOnlyList<DetachedExit> exits)
    {
        var onExit = OnExit;
        if (onExit is null)
        {
            return;
        }

        try
        {
            onExit(exits);
        }
        catch (Exception ex)
        {
            // Ошибка уведомления не должна ронять поллинг остальных,
            // но и молча исчезать не должна (W5-6).
            ReportError(
                $"DetachedProcessManager: сбой уведомления о выходах ({exits.Count} шт.): {ex.Message}");
        }
    }

    private void ReportError(string message)
    {
        try
        {
            OnError?.Invoke(message);
        }
        catch
        {
            // Лог-хук тоже упал — глотаем, поллинг жив.
        }
    }

    private static void DisposeQuietly(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            process.Dispose();
        }
        catch
        {
            // уже мёртв
        }
    }
}