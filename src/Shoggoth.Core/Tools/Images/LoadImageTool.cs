using System.Text;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools.Files;

namespace Shoggoth.Core.Tools.Images;

/// <summary>
/// «Глаза модели» (TOOL_EXPANSION волна E, MULTIMODAL волна 3): загрузка
/// изображений из файлов в контекст модели. Механика: тулза валидирует пути
/// (существует, картинка из whitelist, размер в лимите, песочница ToolPaths —
/// worktree/абсолют, позиция v1) и стейджит каждый через ToolContext.StageImage
/// (провайдер копирует байты в agents/&lt;id&gt;/uploads/). AgentLoop после батча
/// инжектит user-сообщение с вложениями — картинки только в user-роли
/// (MULTIMODAL правило 3 wire-формата). Деградация (endpoint без зрения) —
/// на стороне клиента: заглушка вместо image-части, запрос не падает.
///
/// Регистрация через рефлексию (TOOL_EXPANSION волна R): [Tool] + вложенный
/// Args + ToolSchema.From/ToolBinding.Bind.
/// </summary>
[Tool(ToolNames.LoadImage,
    "Load images from files into your context: pass paths (relative to the agent's working " +
    "directory, or absolute) in the paths parameter. {{load_image_cap}} The images arrive with " +
    "the next request (a user message with attachments) - you will SEE them. Use for debugging " +
    "UI, inspecting screenshots, or reviewing known images. If you do not see them, the " +
    "endpoint has no vision (images degrade to a text stub). png/jpeg/gif/webp.")]
public sealed class LoadImageTool : ITool
{
    /// <summary>Параметры вызова (wire-имена — snake_case от имён свойств).</summary>
    public sealed class Args
    {
        [ToolParameter("Image paths (png/jpeg/gif/webp): relative to the agent's working directory, or absolute.", Required = true)]
        public List<string> Paths { get; set; } = [];
    }

    /// <summary>Кап на количество картинок за один вызов (config/tools.json →
    /// LoadImage.MaxImagesPerCall; -1 = без лимита). Дефолт — при отсутствии
    /// настроек (тесты, изолированная сборка).</summary>
    private readonly ToolLimitsOptions? _limits;
    private static readonly LoadImageLimits DefaultLimits = new();

    private int MaxImagesPerCall =>
        _limits?.LoadImage.MaxImagesPerCall ?? DefaultLimits.MaxImagesPerCall;

    private readonly MultimodalOptions _multimodal;

    public LoadImageTool(MultimodalOptions multimodal, ToolLimitsOptions? limits = null)
    {
        _multimodal = multimodal;
        _limits = limits;
    }

    /// <summary>Описание рендерится лениво ({{load_image_cap}} →
    /// текущее значение настроек — ToolLimitTemplates).</summary>
    public ToolDefinition Definition => ToolLimitTemplates.Render(RawDefinition, _limits);

    private static readonly ToolDefinition RawDefinition = ToolSchema.From<LoadImageTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.StageImage is null)
        {
            return Task.FromResult(
                "Error: стейджинг изображений недоступен в этом контексте (нет каталога данных агента).");
        }

        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);

        if (args.Paths.Count == 0)
        {
            return Task.FromResult("Error: параметр 'paths' пуст — укажите пути к изображениям.");
        }

        // -1 = без лимита (кап контекста отключён — ответственность на юзере).
        if (MaxImagesPerCall > 0 && args.Paths.Count > MaxImagesPerCall)
        {
            return Task.FromResult(
                $"Error: слишком много изображений за вызов ({args.Paths.Count} > {MaxImagesPerCall}). " +
                "Загрузите частями.");
        }

        // #123: снимок корня на старте вызова. Сначала резолвим и валидируем
        // ВСЕ пути (проход 1), потом сверяем корень, потом стейджим (проход 2)
        // — иначе корень может уехать посреди цикла и стейджились бы картинки
        // из двух разных папок, а агент бы этого не заметил.
        var root = context.CaptureRoot();

        var toStage = new List<(string OriginalPath, string FullPath, string Name)>();
        var errors = new List<string>();

        foreach (var path in args.Paths)
        {
            var (fullPath, error) = TryResolve(context, path);
            if (fullPath is null)
            {
                errors.Add($"{path}: {error}");
                continue;
            }

            if (!File.Exists(fullPath))
            {
                errors.Add($"{path}: файл не найден");
                continue;
            }

            if (!ImageMimes.TryGet(fullPath, out var mime))
            {
                errors.Add($"{path}: не картинка (png/jpeg/gif/webp)");
                continue;
            }

            if (!_multimodal.AllowedMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{path}: MIME {mime} вне whitelist загрузок");
                continue;
            }

            var size = new FileInfo(fullPath).Length;
            if (size > _multimodal.MaxUploadBytes)
            {
                errors.Add($"{path}: размер {size / 1024 / 1024} МБ превышает лимит " +
                           $"{_multimodal.MaxUploadBytes / 1024 / 1024} МБ");
                continue;
            }

            toStage.Add((path, fullPath, Path.GetFileName(fullPath)));
        }

        // #123: корень уехал во время резолва/валидации — ничего не стейджим,
        // честный отказ (агент повторит от нового корня).
        var mismatch = context.RootMismatch(root);
        if (mismatch is not null)
        {
            return Task.FromResult(context.Fail(mismatch));
        }

        var staged = new List<string>();
        foreach (var (originalPath, fullPath, name) in toStage)
        {
            var attachment = context.StageImage(fullPath);
            if (attachment is null)
            {
                errors.Add($"{originalPath}: не удалось стейджить (копия в uploads/)");
                continue;
            }

            staged.Add(name);
        }

        if (staged.Count == 0)
        {
            return Task.FromResult("Error: не загружено ни одного изображения. " + string.Join("; ", errors));
        }

        var sb = new StringBuilder();
        sb.Append("Загружено изображений: ").Append(staged.Count).Append(" (")
          .Append(string.Join(", ", staged)).Append("). ");
        sb.Append("Они появятся в следующем запросе (user-сообщение с вложениями). ");
        sb.Append("Если вы их не видите — у endpoint'а нет зрения (картинки деградируют в заглушку).");
        if (errors.Count > 0)
        {
            sb.Append("\nОшибки по другим путям: ").Append(string.Join("; ", errors));
        }

        return Task.FromResult(sb.ToString());
    }

    /// <summary>
    /// Резолв пути источника: песочница файловых тулз (относительный — от
    /// WorkDir без выхода; абсолютный — как есть, позиция v1).
    /// </summary>
    private static (string? FullPath, string? Error) TryResolve(ToolContext context, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, "пустой путь");
        }

        var (fullPath, error) = ToolPaths.Resolve(context, path, "paths");

        // ToolPaths отчитывается префиксом «Error: » (другие тулзы возвращают
        // его как есть — там он к месту); здесь ошибка входит в составное
        // сообщение «путь: ошибка» — префикс дублировался бы.
        if (error is not null && error.StartsWith("Error: ", StringComparison.Ordinal))
        {
            error = error["Error: ".Length..];
        }

        return (fullPath, error);
    }
}