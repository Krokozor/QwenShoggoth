namespace Shoggoth.Core.Bundles;

/// <summary>
/// Манифест бандла (SCRIPT_BUNDLES волна 3): <c>config/bundles/&lt;id&gt;.json</c>.
/// Бандл — упакованный домейн инструментов: исходники тулз, компилируемые на
/// ходу против API ядра (source-is-truth: после обновления харнесса сломанный
/// бандл становится compile-error при загрузке, а не тихим runtime-сбоем).
///
/// Билд-ин бандлы (браузер) манифестом не описываются: их регистрация живёт в
/// композиционном корне хоста (delegate), а манифест — только для source-бандлов.
/// </summary>
public sealed class BundleManifest
{
    /// <summary>Wire-формат манифеста (эволюция схемы: v1 — текущий).</summary>
    public const string CurrentFormat = "shoggoth.bundle/v1";

    public string Format { get; set; } = CurrentFormat;

    /// <summary>Id бандла (имя файла, безопасное: латиница/цифры/'-'/'_').</summary>
    public string Id { get; set; } = "";

    /// <summary>Отображаемое имя.</summary>
    public string? Name { get; set; }

    /// <summary>Исходники тулз бандла (path — имя файла в диагностике компиляции).</summary>
    public List<BundleSource> Sources { get; set; } = [];

    /// <summary>Структурная валидация перед загрузкой/импортом.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!string.Equals(Format, CurrentFormat, StringComparison.Ordinal))
        {
            errors.Add($"формат '{Format}' не поддерживается (ожидался '{CurrentFormat}')");
        }

        if (string.IsNullOrWhiteSpace(Id) || !IsSafeId(Id))
        {
            errors.Add($"id '{Id}' недопустим (латиница/цифры/'-'/'_', непустой)");
        }

        if (Sources.Count == 0)
        {
            errors.Add("бандл без исходников");
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Sources)
        {
            if (string.IsNullOrWhiteSpace(source.Path) || !IsSafeFileName(source.Path))
            {
                errors.Add($"путь исходника '{source.Path}' недопустим");
            }
            else if (!paths.Add(source.Path))
            {
                errors.Add($"дубль пути исходника '{source.Path}'");
            }

            if (string.IsNullOrWhiteSpace(source.Content))
            {
                errors.Add($"исходник '{source.Path}' пуст");
            }
        }

        return errors;
    }

    /// <summary>Безопасный идентификатор: латиница/цифры/'-'/'_' (как id профиля/тулзы).</summary>
    public static bool IsSafeId(string value) =>
        value.Length > 0
        && value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

    /// <summary>
    /// Безопасное имя файла исходника: те же символы, что id, плюс точка
    /// (расширение), но без сегментов пути и '..' (path traversal отсечён).
    /// </summary>
    public static bool IsSafeFileName(string value) =>
        value.Length > 0
        && !value.Contains("..", StringComparison.Ordinal)
        && value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
            or '-' or '_' or '.');
}

/// <summary>Исходник бандла: имя файла + содержимое.</summary>
public sealed class BundleSource
{
    public string Path { get; set; } = "";
    public string Content { get; set; } = "";
}