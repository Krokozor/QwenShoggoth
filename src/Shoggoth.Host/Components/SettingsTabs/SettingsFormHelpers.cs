namespace Shoggoth.Host.Components.SettingsTabs;

/// <summary>
/// Общие хелперы форм вкладок настроек: подсветка некорректного ввода и
/// правила лимитов. Поделили между дочерними компонентами вкладок, чтобы
/// правила «-1 = без лимита / только положительные» жили в одном месте.
/// </summary>
public static class SettingsFormHelpers
{
    /// <summary>Класс поля: красная рамка, если значение не проходит правило.</summary>
    public static string InvalidClass(bool valid) => valid ? string.Empty : "input-invalid";

    /// <summary>Кап контекста/таймаут: -1 (без лимита) или положительное число.</summary>
    public static bool IsUnlimitedCap(int value) => value is -1 or > 0;

    /// <summary>Лимит только положительный (memory-страховка, ReDoS, редиректы, URL).</summary>
    public static bool IsPositiveLimit(int value) => value >= 1;

    /// <summary>Список из textarea: разделители — запятая, точка с запятой,
    /// перенос строки и пробел; дубликаты (без учёта регистра) схлопываются.</summary>
    public static List<string> ParseToolList(string text) =>
        text.Split([',', ';', '\n', ' '],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
