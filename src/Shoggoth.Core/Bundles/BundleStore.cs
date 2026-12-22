using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Bundles;

/// <summary>
/// Хранилище манифестов бандлов (<c>config/bundles/&lt;id&gt;.json</c>,
/// SCRIPT_BUNDLES волна 3). Глобальные бандлы рядом с профилями/воркфлоу
/// (версионируются в git). Имя файла = id бандла. Чтение — <see cref="Load"/>
/// (битый файл — пропуск с предупреждением, не крах, паттерн WorkflowStore);
/// запись/удаление — здесь.
/// </summary>
public static class BundleStore
{
    public static string PathFor(string bundlesDir, string id)
    {
        if (!BundleManifest.IsSafeId(id))
        {
            throw new ArgumentException(
                $"Недопустимый id бандла '{id}' (допустимы: латиница, цифры, '-', '_')",
                nameof(id));
        }

        return Path.Combine(bundlesDir, $"{id}.json");
    }

    public static IReadOnlyList<BundleManifest> Load(
        string bundlesDir, Action<string>? warning = null)
    {
        var result = new List<BundleManifest>();
        if (!Directory.Exists(bundlesDir))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(bundlesDir, "*.json"))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<BundleManifest>(
                    File.ReadAllText(file), DomainJson.Options);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
                {
                    warning?.Invoke($"{Path.GetFileName(file)}: нет id — пропущен");
                    continue;
                }

                result.Add(manifest);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Битый файл или сбой IO не роняют старт хоста — пропускаем.
                warning?.Invoke($"{Path.GetFileName(file)}: пропущен ({ex.Message})");
            }
        }

        return result;
    }

    public static void Save(string bundlesDir, BundleManifest manifest)
    {
        Directory.CreateDirectory(bundlesDir);
        // Indented — читаемый вид версионируемых config/bundles/*.json
        // (исходники тулз внутри — диффы в git читаемы).
        AtomicFile.WriteAllText(
            PathFor(bundlesDir, manifest.Id),
            JsonSerializer.Serialize(manifest, DomainJson.Indented));
    }

    public static bool Delete(string bundlesDir, string id)
    {
        var path = PathFor(bundlesDir, id);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}