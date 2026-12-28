using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Config;

/// <summary>
/// Хранилище runtime-порядка тулз (config/tools-order.json, ROLE_TOOL_ACCESS §4):
/// sparse-карта «имя тулзы → order». Отсутствующий/битый файл → пустая карта с
/// предупреждением (та же политика, что у tools.json: конфиг пользователя не
/// затирается молча, но и не роняет хост). Хранятся ТОЛЬКО переопределения —
/// дефолты (compile-time Order / порядок регистрации) не дублируются.
/// </summary>
public static class ToolOrderStore
{
    /// <summary>Загрузить порядок; отсутствующий/битый файл → пустая карта.</summary>
    public static Dictionary<string, int> Load(string path, Action<string>? warning = null)
    {
        var loaded = JsonConfigStore.Load(
            path, "tools-order.json", EmptyMap, warning, "пустой порядок");

        // Имена тулз в проекте регистронезависимы (реестр, ToolPolicy,
        // ToolOrphans — OrdinalIgnoreCase); возвращаем карту с той же
        // семантикой. Ключи, отличающиеся лишь регистром, → последний побеждает
        // (индексатор, без исключения): файл мог правиться руками.
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in loaded)
        {
            result[pair.Key] = pair.Value;
        }

        return result;
    }

    private static Dictionary<string, int> EmptyMap() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сохранить (читаемый вид: отступы — файл правят и люди, и UI).</summary>
    public static void Save(string path, Dictionary<string, int> orders) =>
        JsonConfigStore.Save(path, orders);
}