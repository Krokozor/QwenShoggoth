using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.Agents;
using Shoggoth.Core.IO;

namespace Shoggoth.Infrastructure.Profiles;

/// <summary>
/// Хранилище профилей агентов (config/profiles/<id>.json) — горячий CRUD из UI.
/// Чтение — ProfileLoader; здесь запись/удаление. Имя файла = id профиля.
/// </summary>
public static class ProfileStore
{
    /// <summary>
    /// Опции записи: читаемый вид (отступы, кириллица без \u-эскейпов) и
    /// camelCase-имена — формат версионированных config/profiles/*.json
    /// (ProfileLoader.WriteDefault). Иначе сохранение из UI переписывало бы
    /// файл в компактный PascalCase с \u-эскейпами — нечитаемые диффы в git.
    /// Чтение регистронезависимо (ProfileLoader), на совместимость не влияет.
    /// </summary>
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    /// <summary>
    /// Id профиля безопасен как имя файла: латиница, цифры, '-', '_'.
    /// Иначе '../evil' выведет запись за пределы config/profiles.
    /// </summary>
    public static bool IsValidId(string profileId) =>
        profileId.Length > 0
        && profileId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string PathFor(string profilesDir, string profileId)
    {
        if (!IsValidId(profileId))
        {
            throw new ArgumentException(
                $"Недопустимый id профиля '{profileId}' (допустимы: латиница, цифры, '-', '_')",
                nameof(profileId));
        }

        return Path.Combine(profilesDir, $"{profileId}.json");
    }

    public static void Save(string profilesDir, AgentProfile profile)
    {
        Directory.CreateDirectory(profilesDir);
        AtomicFile.WriteAllText(
            PathFor(profilesDir, profile.Id),
            JsonSerializer.Serialize(profile, WriteOptions));
    }

    public static bool Delete(string profilesDir, string profileId)
    {
        var path = PathFor(profilesDir, profileId);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}