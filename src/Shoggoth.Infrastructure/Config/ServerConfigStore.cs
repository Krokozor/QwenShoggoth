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
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // D-15 (волна 4): битый файл ИЛИ сбой IO — конфиг игнорируется, но
            // старт хоста не роняем (раньше IOException пролетал наружу).
            warning?.Invoke($"servers.json: {ex.Message} — конфиг игнорируется");
            return [];
        }
    }

    public static void Save(string path, IReadOnlyList<ServerEndpoint> endpoints) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(endpoints.Where(e => !e.GatewayManaged), DomainJson.Options));

    /// <summary>
    /// Разбирает массив endpoint'ов из JSON-текста (импорт из экспорта бота
    /// `/provider shoggoth_config` или любой фрагмент servers.json — регистр
    /// ключей не важен). Null + описание ошибки при разборе/валидации.
    /// Id и BaseUrl обязательны; MaxParallel клампится к ≥1; дубликаты Id
    /// внутри импорта сворачиваются (первый побеждает).
    /// </summary>
    public static List<ServerEndpoint>? TryParse(string json, out string? error)
    {
        error = null;

        List<ServerEndpoint> endpoints;
        try
        {
            var deserialized = JsonSerializer.Deserialize<List<ServerEndpoint>>(json, DomainJson.Options);
            if (deserialized is null || deserialized.Count == 0)
            {
                error = "JSON пуст — массив endpoint'ов пуст.";
                return null;
            }
            endpoints = deserialized;
        }
        catch (JsonException ex)
        {
            error = $"Не удалось разобрать JSON: {ex.Message}";
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ServerEndpoint>();
        foreach (var e in endpoints)
        {
            if (string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.BaseUrl))
            {
                error = "У каждого endpoint'а обязательны Id и BaseUrl.";
                return null;
            }
            if (!seen.Add(e.Id.Trim()))
                continue; // дубликат Id внутри импорта — оставляем первый

            result.Add(new ServerEndpoint
            {
                Id = e.Id.Trim(),
                BaseUrl = e.BaseUrl.Trim(),
                Model = e.Model?.Trim() ?? "",
                MaxParallel = Math.Max(1, e.MaxParallel),
                Priority = e.Priority,
                ContextLimit = Math.Max(0, e.ContextLimit),
                OutputLimit = Math.Max(0, e.OutputLimit),
                ApiKey = string.IsNullOrWhiteSpace(e.ApiKey) ? null : e.ApiKey.Trim(),
                // Импорт не должен терять зрение (MULTIMODAL волна 1): объект
                // пересобирается поле-в-поле — без явного переноса Vision
                // импорт из экспорта бота сбрасывал его в false.
                Vision = e.Vision,
                // SERVER_TOGGLE: то же правило — выключение сервера не должно
                // теряться при импорте из экспорта бота.
                Enabled = e.Enabled,
            });
        }

        return result;
    }
}