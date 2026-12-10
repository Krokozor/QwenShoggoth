using System.Text.Json;
using Shoggoth.Core.Git;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Загрузка/сохранение конфигурации репозиториев (config/repos.json, DESIGN.md §9.1 —
/// «где живёт код» настраиваемо). Битый файл → пустой список с предупреждением.
/// Формат: [{"name": "main", "path": "V:/repo", "baseBranch": "main"}]
/// </summary>
public static class RepoConfigLoader
{
    public static IReadOnlyList<RepoConfig> Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var repos = JsonSerializer.Deserialize<List<RepoConfig>>(
                File.ReadAllText(path), DomainJson.Options);
            return repos ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // D-15 (волна 4): битый файл ИЛИ сбой IO — конфиг игнорируется,
            // старт хоста не роняем.
            warning?.Invoke($"repos.json: {ex.Message} — конфиг игнорируется");
            return [];
        }
    }

    public static void Save(string path, IReadOnlyList<RepoConfig> repos) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(repos, DomainJson.Options));
}