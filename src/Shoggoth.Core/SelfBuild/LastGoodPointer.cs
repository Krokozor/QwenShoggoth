using Shoggoth.Core.IO;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Указатель последней стабильной версии (run/last-good.txt, QP SwapService-паттерн):
/// версия, отработавшая дольше healthyRun. Watchdog откатывает к ней pointer, когда
/// текущая версия крашится в цикле; RebuildService защищает её от prune.
/// Формат и семантика — как у <see cref="VersionPointer"/>, но это «страховка»,
/// а не «активная версия».
/// </summary>
public static class LastGoodPointer
{
    public const string FileName = "last-good.txt";

    /// <summary>Null — ещё не было подтверждённо стабильной версии (или файл бит).</summary>
    public static string? Read(string runDir)
    {
        var path = Path.Combine(runDir, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path).Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public static void Write(string runDir, string versionId) =>
        AtomicFile.WriteAllText(Path.Combine(runDir, FileName), versionId + "\n");
}