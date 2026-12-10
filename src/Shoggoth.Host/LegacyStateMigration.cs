namespace Shoggoth.Host;

/// <summary>
/// Одноразовая миграция legacy-состояния (C-1): из ContentRoot (src/Shoggoth.Host
/// в dev, run/&lt;version&gt; в проде) в канонические repoRoot/data|config.
/// Best-effort: копируем только если приёмник пуст, worktree не трогаем
/// (git-метаданные привязаны к абсолютным путям — пересоздаются при назначении
/// задачи). Вынесено из Program.cs (аудит): это не DI-логика композиционного
/// корня, а изолированная файловая операция.
/// </summary>
internal static class LegacyStateMigration
{
    public static void Migrate(string contentRoot, string repoRoot, string dataDir, string configDir)
    {
        if (Path.GetFullPath(contentRoot)
            .Equals(Path.GetFullPath(repoRoot), StringComparison.OrdinalIgnoreCase))
        {
            return; // ContentRoot == корень репо — мигрировать нечего
        }

        try
        {
            MigrateTree(Path.Combine(contentRoot, "data"), dataDir, skipDirNames: ["workspaces"]);
            MigrateTree(Path.Combine(contentRoot, "config"), configDir, skipDirNames: []);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[migrate] не удалось перенести legacy-состояние: {ex.Message}");
        }
    }

    private static void MigrateTree(string source, string target, string[] skipDirNames)
    {
        if (!Directory.Exists(source) || Directory.Exists(target))
        {
            return; // приёмник уже есть — не перетираем (миграция одноразовая)
        }

        if (!Directory.EnumerateFileSystemEntries(source).Any())
        {
            return; // источник пуст
        }

        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            if (skipDirNames.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        Console.Error.WriteLine($"[migrate] {source} → {target}");
    }

    private static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyTree(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
