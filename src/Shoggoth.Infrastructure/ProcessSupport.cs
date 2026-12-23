using System.Diagnostics;
using System.Text;

namespace Shoggoth.Infrastructure;

/// <summary>
/// Общие хелперы исполнения процессов (D-7, аудит волны 4): ProcessRunner и
/// GitService имели дублированный код с одинаковым дефектом — вечное ожидание
/// пайпов, которые держит потомок процесса.
/// </summary>
internal static class ProcessSupport
{
    /// <summary>
    /// Grace-период чтения вывода после выхода процесса: если потомок унаследовал
    /// хендлы stdout/stderr (узлы MSBuild, git-хуки), ReadToEndAsync не завершится
    /// никогда — ждём ограниченного времени, затем убиваем дерево и читаем best-effort.
    /// </summary>
    public static readonly TimeSpan DefaultPipeReadGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Дедлайн best-effort чтения в SafeAsync: процесс уже мёртв/убит, пайпы
    /// могут висеть — ждём полсекунды. ReadCappedAsync отдаёт результат только
    /// по EOF (инкрементального буфера нет), поэтому при дедлайне вывод ПУСТ,
    /// а не частичный (аудит 2026-12-23 раунд 2 #7).
    /// </summary>
    private static readonly TimeSpan BestEffortReadDeadline = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Потолок вывода процесса (W5-4, аудит волны 5): ReadToEndAsync без капа —
    /// одна команда с гигабайтным выводом роняет хост по OOM (кап AgentLoop
    /// применяется ПОСЛЕ полной материализации строки). При превышении хвост
    /// дренируется и отбрасывается — процесс не блокируется на полном пайпе.
    /// </summary>
    public const int DefaultMaxOutputChars = 4 * 1024 * 1024;

    /// <summary>
    /// Чтение вывода с капом: возвращает текст (не длиннее maxChars) и флаг
    /// обрезки. Читает до EOF даже после превышения капа (drain), иначе процесс
    /// мог бы заблокироваться на записи в полный пайп-буфер.
    /// onChunk (TOOL_VISIBILITY волна 3) — живой стрим: каждый прочитанный
    /// фрагмент уходит наблюдателю ДО каппинга (живая консоль видит всё, что
    /// написал процесс, даже сверх капа); исключение наблюдателя чтение не ломает.
    /// </summary>
    public static async Task<(string Text, bool Truncated)> ReadCappedAsync(
        TextReader reader, int maxChars = DefaultMaxOutputChars, Action<string>? onChunk = null)
    {
        maxChars = Math.Max(maxChars, 0);
        var buffer = new char[8192];
        var sb = new StringBuilder(Math.Min(maxChars, 64 * 1024));
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            if (onChunk is not null)
            {
                try
                {
                    onChunk(new string(buffer, 0, read));
                }
                catch
                {
                    // Наблюдатель живого стрима — не критичен чтению.
                }
            }

            if (truncated)
            {
                continue; // драним и отбрасываем
            }

            if (sb.Length + read <= maxChars)
            {
                sb.Append(buffer, 0, read);
            }
            else
            {
                sb.Append(buffer, 0, maxChars - sb.Length);
                truncated = true;
            }
        }

        return (sb.ToString(), truncated);
    }

    /// <summary>Best-effort чтение вывода убитого/брошенного процесса (короткий дедлайн).</summary>
    public static async Task<(string Text, bool Truncated)> SafeAsync(
        Task<(string Text, bool Truncated)> task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(BestEffortReadDeadline));
        return completed == task && task.IsCompletedSuccessfully ? task.Result : ("", false);
    }

    /// <summary>Убить дерево процесса (best-effort: процесс мог уже умереть).</summary>
    public static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // процесс уже мёртв
        }
    }

    /// <summary>
    /// Режет поток чанков (произвольные фрагменты чтения пайпа) на строки:
    /// живой стрим вывода для наблюдателей (ProcessRunner.onOutputLine).
    /// Один экземпляр на один пайп (stdout/stderr) — раздельные буферы,
    /// без общего состояния. Неполная строка без завершающего \n копится до
    /// следующего чанка (на EOF не сбрасывается: наблюдателю прогресса она
    /// ничего не даёт).
    /// </summary>
    public sealed class LineSplitter
    {
        private readonly Action<string> _emit;
        private readonly StringBuilder _pending = new();

        public LineSplitter(Action<string> emit) => _emit = emit;

        public void Feed(string chunk)
        {
            _pending.Append(chunk);
            var text = _pending.ToString();
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n')
                {
                    continue;
                }

                var line = text.AsSpan(start, i - start).TrimEnd('\r').ToString();
                start = i + 1;
                if (line.Length > 0)
                {
                    _emit(line);
                }
            }

            _pending.Clear();
            _pending.Append(text, start, text.Length - start);
        }
    }

    /// <summary>
    /// Прочитать stdout/stderr после выхода процесса с grace-дедлайном (D-7).
    /// PipesStuck=true — потомок держал пайпы: дерево убито, вывод дочитывается
    /// best-effort (до 500 мс на пайп; если потомок держит хендл дольше — вывод
    /// пуст, частичного буфера не существует — аудит 2026-12-23 раунд 2 #7).
    /// OutputTruncated — вывод упёрся в кап (W5-4): хвост отброшен, вызывающий
    /// добавляет пометку.
    /// </summary>
    public static async Task<(string Stdout, string Stderr, bool PipesStuck, bool OutputTruncated)>
        ReadOutputAfterExitAsync(
            Task<(string Text, bool Truncated)> stdoutTask,
            Task<(string Text, bool Truncated)> stderrTask,
            Process process,
            TimeSpan? grace = null)
    {
        var readAll = Task.WhenAll(stdoutTask, stderrTask);
        await Task.WhenAny(readAll, Task.Delay(grace ?? DefaultPipeReadGrace));
        if (readAll.IsCompleted)
        {
            var (stdout, stdoutTruncated) = await stdoutTask;
            var (stderr, stderrTruncated) = await stderrTask;
            return (stdout, stderr, false, stdoutTruncated || stderrTruncated);
        }

        KillTree(process);
        var (partialStdout, _) = await SafeAsync(stdoutTask);
        var (partialStderr, _) = await SafeAsync(stderrTask);
        return (partialStdout, partialStderr, true, false);
    }
}