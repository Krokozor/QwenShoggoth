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
        catch (JsonException ex)
        {
            warning?.Invoke($"repos.json: битый JSON — конфиг игнорируется ({ex.Message})");
            return [];
        }
    }

    public static void Save(string path, IReadOnlyList<RepoConfig> repos) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(repos, DomainJson.Options));
}