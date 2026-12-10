using System.Diagnostics;
using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools.Shell;

namespace Shoggoth.Infrastructure.Shell;

/// <summary>
/// Реализация IPtyService: сессии ConPTY в памяти (хендлы PTY после рестарта
/// хоста не восстановить — лог читать можно, печатать нет; IsRunning → false).
/// Курсор чтения per-pid (ReadNew отдаёт только новый вывод — диалоговый цикл
/// REPL самовыравнивается: send → read → send → read).
///
/// Волна 5 (W5-1/W5-2/W5-3):
/// - живость сессии — по реальному состоянию процесса (раньше: членство в
///   словаре → мёртвые сессии жили вечно, детект краша в pty_start был мёртвым
///   кодом, хендлы текли);
/// - декодирование вывода — персистентный Decoder на сессию (чанк, обрывающий
///   UTF-8 последовательность посередине, больше не даёт U+FFFD — кириллица
///   рвалась на каждом нечётном сдвиге курсора);
/// - владелец сессии — AgentId запустившего агента; чужой pid Send/ReadNew
///   отклоняют (иначе любой агент читает/печатает в терминал любого другого).
/// </summary>
public sealed class PtyService : IPtyService, IDisposable
{
    private sealed class Session
    {
        public required PtyProcess Pty { get; init; }
        public required AgentId Owner { get; init; }
        public long ReadOffset { get; set; }

        /// <summary>
        /// Персистентный декодер UTF-8: незавершённая последовательность в хвосте
        /// чанка буферизуется до байтов следующего ReadNew (иначе U+FFFD).
        /// </summary>
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, Session> _sessions = [];
    private readonly Action<string>? _log;

    public PtyService()
        : this(log: null)
    {
    }

    public PtyService(Action<string>? log) => _log = log;

    public Task<(int Pid, string LogPath)> StartAsync(
        string commandLine,
        string workingDir,
        string logPath,
        AgentId owner,
        CancellationToken cancellationToken = default)
    {
        PtyProcess pty;
        try
        {
            pty = PtyProcess.Start(commandLine, workingDir, logPath);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"✗ pty не стартовал: {ex.Message}");
            return Task.FromException<(int, string)>(
                new InvalidOperationException($"не удалось запустить PTY: {ex.Message}", ex));
        }

        _log?.Invoke($"▶ pty pid={pty.Pid}: {Truncate(commandLine)}");

        lock (_gate)
        {
            _sessions[pty.Pid] = new Session { Pty = pty, Owner = owner };
        }

        return Task.FromResult((pty.Pid, pty.LogPath));
    }

    public void Send(int pid, AgentId owner, byte[] bytes)
    {
        var session = RequireSession(pid, owner);
        if (IsProcessAlive(pid))
        {
            session.Pty.Send(bytes);
            return;
        }

        RemoveDead(pid, session);
        throw new InvalidOperationException($"PTY-процесс {pid} завершился");
    }

    public string ReadNew(int pid, AgentId owner, int maxBytes)
    {
        // Мёртвая сессия читается как обычная (финальный вывод агента);
        // уборка — CleanupDeadSessions/IsRunning/Send, а не здесь: мгновенное
        // удаление при первом чтении потеряло бы хвост лога, если reader ещё
        // не дописал его в файл.
        var session = RequireSession(pid, owner);
        return ReadLog(session, maxBytes);
    }

    public bool IsRunning(int pid)
    {
        Session session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(pid, out session!))
            {
                return false;
            }

            if (IsProcessAlive(pid))
            {
                return true;
            }

            _sessions.Remove(pid);
        }

        DisposeQuietly(session.Pty);
        return false;
    }

    public void CleanupDeadSessions()
    {
        List<Session> dead;
        lock (_gate)
        {
            dead = _sessions.Values.Where(s => !IsProcessAlive(s.Pty.Pid)).ToList();
            foreach (var session in dead)
            {
                _sessions.Remove(session.Pty.Pid);
            }
        }

        foreach (var session in dead)
        {
            DisposeQuietly(session.Pty);
        }
    }

    public void Dispose()
    {
        List<PtyProcess> processes;
        lock (_gate)
        {
            processes = _sessions.Values.Select(s => s.Pty).ToList();
            _sessions.Clear();
        }

        foreach (var process in processes)
        {
            DisposeQuietly(process);
        }
    }

    /// <summary>Сессия под блокировкой: существует и принадлежит агенту.</summary>
    private Session RequireSession(int pid, AgentId owner)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(pid, out var session))
            {
                throw new InvalidOperationException(
                    $"pid {pid} не является PTY-процессом этого хоста (или хост перезапускался — " +
                    "хендлы PTY в памяти, ввод потерян)");
            }

            if (!session.Owner.Equals(owner))
            {
                throw new InvalidOperationException(
                    $"pid {pid} принадлежит другому агенту");
            }

            return session;
        }
    }

    /// <summary>Убрать мёртвую сессию из реестра (диспоуз — вне лока, см. вызывающие).</summary>
    private void RemoveDead(int pid, Session session)
    {
        lock (_gate)
        {
            // Сессия могла уже быть убрана конкурентным IsRunning.
            if (_sessions.TryGetValue(pid, out var current) && ReferenceEquals(current, session))
            {
                _sessions.Remove(pid);
            }
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // pid не найден — процесс мёртв (или давно)
        }
        catch (Exception)
        {
            return false; // хендл недоступен — считаем мёртвым
        }
    }

    private static string Truncate(string text, int max = 160) =>
        text.Length <= max ? text : text[..max] + "…";

    private static void DisposeQuietly(PtyProcess pty)
    {
        try
        {
            pty.Dispose();
        }
        catch
        {
            // уже мёртв
        }
    }

    private static string ReadLog(Session session, int maxBytes)
    {
        var logPath = session.Pty.LogPath;
        if (!File.Exists(logPath))
        {
            return string.Empty;
        }

        try
        {
            lock (session)
            {
                var length = new FileInfo(logPath).Length;
                if (length < session.ReadOffset)
                {
                    session.ReadOffset = 0; // файл пересоздан — честно с нуля
                }

                var available = length - session.ReadOffset;
                if (available <= 0)
                {
                    return string.Empty;
                }

                var toRead = (int)Math.Min(available, Math.Max(maxBytes, 256));
                byte[] buffer;
                int read;
                using (var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    stream.Seek(session.ReadOffset, SeekOrigin.Begin);
                    buffer = new byte[toRead];
                    read = stream.Read(buffer, 0, toRead);
                    session.ReadOffset += read;
                    if (read == 0)
                    {
                        return string.Empty;
                    }
                }

                // Персистентный декодер: незавершённая UTF-8 последовательность
                // в хвосте чанка буферизуется до байтов следующего ReadNew (W5-2).
                var chars = new char[buffer.Length];
                var count = session.Decoder.GetChars(buffer, 0, read, chars, 0);
                return new string(chars, 0, count);
            }
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }
}