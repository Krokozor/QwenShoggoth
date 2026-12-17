using Shoggoth.Core.Tools.Images;

namespace Shoggoth.Core.Chat;

/// <summary>
/// Лимиты мультимодальности (MULTIMODAL волна 2). Мутабельный синглтон:
/// upload-эндпоинт и компакция читают значения при каждом вызове. Битый/
/// отсутствующий конфиг → дефолты этого класса (та же политика, что у
/// ToolLimitsOptions: «просрать лимиты невозможно»).
/// </summary>
public sealed class MultimodalOptions
{
    /// <summary>Максимум размера одной загрузки (байт). Дефолт 10 МБ.</summary>
    public long MaxUploadBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// Whitelist MIME-типов загрузок. Скоуп волны 2 — только картинки; прочее
    /// отклоняется с 400 (шов под text/*-инлайн — бэклог, см. план MULTIMODAL).
    /// Дефолт — из <see cref="ImageMimes.DefaultAllowedMimeTypes"/> (единый
    /// источник с ext→mime-картой и рендером markdown); конфиг может переопределить.
    /// </summary>
    public List<string> AllowedMimeTypes { get; set; } =
        ImageMimes.DefaultAllowedMimeTypes.ToList();

    /// <summary>
    /// Токен-оценка на одно вложение для компакции (MULTIMODAL волна 4):
    /// ContextCompactor не знает реальный размер картинки в токенах, поэтому
    /// прибавляет эту константу на attachment.
    /// </summary>
    public const int DefaultImageTokenEstimate = 1024;

    public int ImageTokenEstimate { get; set; } = DefaultImageTokenEstimate;

    /// <summary>
    /// Максимум файлов за один выбор через 📎 (защита от «выделить всё»).
    /// Кап контекста/UX: -1 = без лимита (ответственность на юзере — можно
    /// навалить сотни файлов). 0 и значения &lt; -1 — мусор (ручная правка)
    /// → дефолт. Та же развилка, что у MaxToolCallsPerTurn/MaxImagesPerCall.
    /// </summary>
    public int MaxFilesPerPick { get; set; } = 20;

    /// <summary>Нелегитимные значения (правки руками) → дефолты класса.</summary>
    public void Sanitize()
    {
        var defaults = new MultimodalOptions();
        if (MaxUploadBytes <= 0) { MaxUploadBytes = defaults.MaxUploadBytes; }
        if (ImageTokenEstimate <= 0) { ImageTokenEstimate = defaults.ImageTokenEstimate; }
        if (MaxFilesPerPick is 0 or < -1) { MaxFilesPerPick = defaults.MaxFilesPerPick; }
        if (AllowedMimeTypes is null || AllowedMimeTypes.Count == 0)
        {
            AllowedMimeTypes = defaults.AllowedMimeTypes;
        }
    }
}