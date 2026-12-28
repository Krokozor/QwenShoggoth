using System.Globalization;
using System.Text.Json;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Единая политика «битый JSON → громкое предупреждение + карантин» (D-2):
/// дедуп предупреждений по ключу (не спамим лог на повторных чтениях) и
/// переименование битого файла в <c>.corrupt-&lt;stamp&gt;</c>. Раньше
/// дублировалось в <see cref="JsonFileStore"/>, <see cref="JsonV2CardStore"/>
/// и <see cref="FileAgentStore"/> (DRY-аудит 2026-12-28, п. 3). Хук
/// вызывающей стороны — <see cref="Action{T}"/>; исключение хука не должно
/// ломать чтение.
/// </summary>
internal static class CorruptReporter
{
    /// <summary>
    /// Предупредить один раз на <paramref name="key"/> (для файлов — путь;
    /// для строк JSONL — путь + сообщение). <paramref name="message"/> —
    /// готовый текст для хука. <paramref name="sync"/> — объект блокировки
    /// вызывающей стороны (если дедуп должен быть атомарен с её операциями).
    /// </summary>
    internal static void ReportOnce(
        HashSet<string> warned, string key, string message, Action<string>? hook, object? sync = null)
    {
        if (sync is not null)
        {
            lock (sync)
            {
                if (!warned.Add(key))
                {
                    return;
                }
            }
        }
        else if (!warned.Add(key))
        {
            return;
        }

        try
        {
            hook?.Invoke(message);
        }
        catch
        {
            // хук логирования не должен ломать чтение
        }
    }

    /// <summary>Карантин: переименование битого файла; занятый файл оставляем на месте.</summary>
    internal static void Quarantine(string path)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            File.Move(path, path + ".corrupt-" + stamp);
        }
        catch (IOException)
        {
            // файл занят (антивирус, другой процесс) — оставляем на месте;
            // следующее чтение повторит попытку.
        }
    }
}
