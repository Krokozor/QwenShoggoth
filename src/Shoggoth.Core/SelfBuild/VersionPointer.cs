using Shoggoth.Core.IO;

namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Указатель активной версии (run/current.txt, QP pointer-layout §17.2):
/// неизменяемые каталоги run/<id> + один текстовый указатель. На Windows
/// каталог под живым процессом нельзя удалить/переименовать — отсюда pointer,
/// а не replace.
/// </summary>
public static class VersionPointer
{
    public const string PointerFileName = "current.txt";

    public static string? Read(string runDir)
    {
        var path = Path.Combine(runDir, PointerFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path).Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public static void Write(string runDir, string versionId) =>
        AtomicFile.WriteAllText(Path.Combine(runDir, PointerFileName), versionId + "\n");
}