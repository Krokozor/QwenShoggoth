using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище LLM-эндпоинтов (config/servers.json, DESIGN.md §5.3).
/// Формат: [{"id": "...", "baseUrl": "...", "model": "...", "maxParallel": 4, "priority": 0}].
/// Битый файл → пустой список с предупреждением (та же политика, что у repos/profiles).
/// </summary>
public static class ServerConfigStore
{
    public static IReadOnlyList<ServerEndpoint> Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var endpoints = JsonSerializer.Deserialize<List<ServerEndpoint>>(
                File.ReadAllText(path), DomainJson.Options);
            return endpoints ?? [];
        }
        catch (JsonException ex)
        {
            warning?.Invoke($"servers.json: битый JSON — конфиг игнорируется ({ex.Message})");
            return [];
        }
    }

    public static void Save(string path, IReadOnlyList<ServerEndpoint> endpoints) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(endpoints, DomainJson.Options));
}