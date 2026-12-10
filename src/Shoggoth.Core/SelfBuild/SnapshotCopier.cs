namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Снапшот дерева исходников перед сборкой (DESIGN.md §17.2: точка возврата,
/// если новая версия сломает код). Копирует src/tests/tools + корневые файлы
/// (*.slnx/*.md/*.props), пропуская bin/obj/.git и прочий мусор.
/// </summary>
public sealed class SnapshotCopier
{
    private static readonly string[] SourceDirs = ["src", "tests", "tools"];

    /// <summary>Мусор, исключаемый на любой глубине (артефакты сборки, VCS, IDE).</summary>
    private static readonly string[] GlobalExcludedDirNames =
    [
        "bin", "obj", ".git", ".vs", ".idea", "node_modules", "TestResults",
    ];

    /// <summary>
    /// Runtime-каталоги, исключаемые ТОЛЬКО на верхнем уровне исходных деревьев.
    /// Вложенный "config" (например, src/Shoggoth.Host/config — дефолтные профили)
    /// — это исходники, он обязан попасть в снапшот (волна 2, P3-20).
    /// </summary>
    private static readonly string[] RootExcludedDirNames =
    [
        "config", "data", "run", "logs",
    ];

    private static readonly string[] RootFilePatterns =
        ["*.slnx", "*.sln", "*.md", "*.props", "*.targets", "global.json"];

    public void Snapshot(string repoRoot, string snapshotDir)
    {
        Directory.CreateDirectory(snapshotDir);

        foreach (var dirName in SourceDirs)
        {
            var source = Path.Combine(repoRoot, dirName);
            if (!Directory.Exists(source))
            {
                continue;
            }

            CopyDirectory(source, Path.Combine(snapshotDir, dirName), isRoot: true);
        }

        foreach (var pattern in RootFilePatterns)
        {
            foreach (var file in Directory.EnumerateFiles(repoRoot, pattern))
            {
                File.Copy(file, Path.Combine(snapshotDir, Path.GetFileName(file)), overwrite: true);
            }
        }
    }

    private static void CopyDirectory(string source, string target, bool isRoot)
    {
        Directory.CreateDirectory(target);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (GlobalExcludedDirNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (isRoot && RootExcludedDirNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyDirectory(dir, Path.Combine(target, name), isRoot: false);
        }
    }
}