namespace Shoggoth.Core.IO;

/// <summary>
/// Атомарная запись файлов состояния (перенос из QwenPlayground, DESIGN.md §16.16):
/// temp-файл с уникальным именем → File.Replace (атомарен на NTFS) → ретраи с
/// бэкоффом на мгновенные блокировки (антивирус/индексатор). Последний резерв —
/// прямая копия («потеря атомарности лучше потери файла»).
/// Уникальное имя temp обязательно: общий .tmp у двух писателей привёл бы к
/// публикации полузаписанного файла через Replace.
/// </summary>
public static class AtomicFile
{
    /// <summary>Опциональный обработчик предупреждений (Host wires в логирование).</summary>
    public static Action<string>? Warning { get; set; }

    public static void WriteAllText(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{path}.{Guid.NewGuid().ToString("N")[..8]}.tmp";
        try
        {
            File.WriteAllText(temp, contents);

            var delays = new[] { 50, 150, 400, 900 };
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        if (attempt < delays.Length)
                        {
                            File.Replace(temp, path, destinationBackupFileName: null);
                            return;
                        }

                        // Последний резерв: обычная запись поверх (temp уже содержит данные).
                        Warning?.Invoke(
                            $"AtomicFile: НЕАТОМАРНАЯ запись {path} " +
                            $"(файл был заблокирован, {delays.Length} ретраев не помогли).");
                        File.Copy(temp, path, overwrite: true);
                        File.Delete(temp);
                        return;
                    }

                    File.Move(temp, path);
                    return;
                }
                catch (IOException) when (attempt < delays.Length)
                {
                    Thread.Sleep(delays[attempt]);
                }
            }
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // не мешаем пробросу исходной ошибки уборкой временного файла
            }

            throw;
        }
    }
}