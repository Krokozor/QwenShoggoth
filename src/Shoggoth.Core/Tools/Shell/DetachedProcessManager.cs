using System.Diagnostics;
using Shoggoth.Core.Agents;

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
/// Реестр detach-процессов агентов (порт DetachManager QP, облегчённый вариант):
/// pid → команда → лог. Поллинг выходов (Host-сервис) → колбэк OnExit → wake агента.
///
/// Отличия от QP сознательные:
/// - логи и трекинг пер-агент, не пер-сессию (у Shoggoth агент = сессия);
/// - нет processes.json-персиста: после рестарта хоста трекинг теряется, но
///   лог-файлы на диске остаются, а процессы живут — агент найдёт их через
///   action=list у соседа или tasklist. Персист — кандидат на v2;
/// - нет state-анонсера (у нас нет state-блока): событие идёт в inbox + wake.
/// </summary>
public sealed class DetachedProcessManager
{
    private readonly object _gate = new();
    private readonly List<Entry> _tracked = [];

    private sealed record Entry(
        AgentId AgentId,
        int Pid,
        string Command,
        string LogPath,
        DateTimeOffset StartedAt,
        Process? Process);

    /// <summary>
    /// Колбэк выхода (Host wires: supervisor.Send + wake). Вызывается ВНЕ лока,
    /// вне потока поллинга — обработчик сам решает, как уведомлять.
    /// </summary>
    public Action<DetachedExit>? OnExit { get; set; }

    /// <summary>
    /// Ошибки колбэка OnExit (W5-6, волна 5): раньше глушились пустым catch —
    /// сбой уведомления исчезал бесследно. Host wires в логирование.
    /// </summary>
    public Action<string>? OnError { get; set; }

    /// <summary>
    /// Записать detach-процесс. process — если он у нас на руках (shell detach):
    /// точный ExitCode. process=null (PTY: хендл Win32, не .NET Process) —
    /// живость по pid, ExitCode будет -1.
    /// </summary>
    public void Track(AgentId agentId, int pid, string command, string logPath, Process? process = null)
    {
        lock (_gate)
        {
            _tracked.Add(new Entry(agentId, pid, command, logPath, DateTimeOffset.UtcNow, process));
        }
    }

    /// <summary>Процессы агента (action=list в тулзе).</summary>
    public IReadOnlyList<DetachedProcessInfo> List(AgentId agentId)
    {
        lock (_gate)
        {
            return _tracked
                .Where(t => t.AgentId == agentId)
                .Select(t => new DetachedProcessInfo(t.AgentId, t.Pid, t.Command, t.LogPath, t.StartedAt))
                .ToList();
        }
    }

    /// <summary>
    /// Проверить выходы: мёртвые — из реестра, колбэк на каждый. Вызывается
    /// фоновым сервисом Host (период поллинга).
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
                if (entry.Process is { } process)
                {
                    try
                    {
                        process.Dispose();
                    }
                    catch
                    {
                        // уже мёртв
                    }
                }

                exits.Add(new DetachedExit(
                    entry.AgentId, entry.Pid, entry.Command, exitCode,
                    entry.LogPath, entry.StartedAt, DateTimeOffset.UtcNow));
            }
        }

        var onExit = OnExit;
        if (onExit is null)
        {
            return;
        }

        foreach (var exit in exits)
        {
            try
            {
                onExit(exit);
            }
            catch (Exception ex)
            {
                // Ошибка уведомления не должна ронять поллинг остальных,
                // но и молча исчезать не должна (W5-6).
                try
                {
                    OnError?.Invoke(
                        $"DetachedProcessManager: сбой уведомления о выходе pid {exit.Pid}: {ex.Message}");
                }
                catch
                {
                    // лог-хук тоже упал — глотаем, поллинг жив
                }
            }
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

            // PTY-путь: .NET Process-объекта нет — живость по pid.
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
}