using Shoggoth.Core.Chat;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools.Images;

namespace Shoggoth.Host;

/// <summary>
/// Вложения композера чата — единый путь трёх страниц (AgentChat, Agents,
/// Workspace), чтобы поведение не разъезжалось (MULTIMODAL волна 5; паттерн
/// QP MessageCommandsViewModel.AttachFiles / ChatViewModel.SendNowAsync):
/// - <see cref="NewAttachment"/>: байты → uploads/ → чип неотправленных
///   вложений (пустое имя/MIME дополняются здесь же);
/// - <see cref="PrepareSend"/>: разделение при отправке — картинки-whitelist
///   уходят multimodal-вложениями (image-часть запроса), прочее анонсируется
///   в тексте <c>&lt;attachment path="абсолютный"&gt;</c>: агент читает файл
///   read_file'ом, MessageView рендерит только картинки (в ChatAttachment
///   не-картинки не кладём).
/// </summary>
public static class ChatAttachments
{
    /// <summary>Лимит файлов за один выбор через 📄 (защита от «выделить всё»).</summary>
    public const int MaxFilesPerPick = 20;

    /// <summary>Сохранить байты в uploads/ агента → чип неотправленных вложений.</summary>
    public static ChatAttachment NewAttachment(
        IAgentStore store,
        string agentId,
        string fileName,
        string mime,
        byte[] bytes)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? FallbackName(mime) : fileName;
        var path = store.SaveUpload(agentId, name, bytes);
        return new ChatAttachment
        {
            Path = path,
            Mime = string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime,
            SizeBytes = bytes.Length,
            Caption = name,
        };
    }

    /// <summary>
    /// Чип вложения из уже сохранённого файла (стриминговые загрузки мимо
    /// byte[]: большие скриншоты из буфера). Имя/MIME-фолбэки — как у
    /// <see cref="NewAttachment"/>; путь — data-root-относительный (тот, что
    /// вернул SaveUpload), ResolveUploadPath отдаёт абсолютный для стрима.
    /// </summary>
    public static ChatAttachment NewAttachmentFromSaved(
        IAgentStore store,
        string agentId,
        string fileName,
        string mime,
        string dataRelativePath,
        long sizeBytes)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? FallbackName(mime) : fileName;
        return new ChatAttachment
        {
            Path = dataRelativePath,
            Mime = string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime,
            SizeBytes = sizeBytes,
            Caption = name,
        };
    }

    /// <summary>Картинка из whitelist (модель увидит её image-частью)?</summary>
    public static bool IsImage(ChatAttachment attachment, MultimodalOptions multimodal) =>
        multimodal.AllowedMimeTypes.Contains(attachment.Mime, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Готовит отправку: текст + картинки-whitelist как attachments. Файлы
    /// прочего типа анонсируются в тексте <c>&lt;attachment path&gt;</c>
    /// (QP SendNowAsync: абсолютный путь — маркер переживает переезд сессии).
    /// </summary>
    public static (string Text, List<ChatAttachment> Images) PrepareSend(
        string draft,
        IReadOnlyList<ChatAttachment> pending,
        IAgentStore store,
        string agentId,
        MultimodalOptions multimodal)
    {
        var images = pending.Where(a => IsImage(a, multimodal)).ToList();
        var files = pending.Where(a => !IsImage(a, multimodal)).ToList();
        if (files.Count == 0)
        {
            return (draft, images);
        }

        var tags = files.Select(f => $"<attachment path=\"{AbsoluteUploadPath(store, agentId, f.Path)}\">");
        return ((draft + "\n" + string.Join("\n", tags)).Trim(), images);
    }

    /// <summary>
    /// Абсолютный путь загруженного файла для тега <c>&lt;attachment&gt;</c>.
    /// SaveUpload возвращает data-root-относительный путь
    /// (agents/&lt;id&gt;/uploads/&lt;file&gt;), ResolveAgentPath резолвит от
    /// каталога агента — снимаем префикс agents/&lt;id&gt;.
    /// </summary>
    private static string AbsoluteUploadPath(
        IAgentStore store,
        string agentId,
        string dataRelativePath)
    {
        var agentDir = Path.Combine(AgentFileNames.AgentsDir, agentId);
        return store.ResolveAgentPath(agentId, Path.GetRelativePath(agentDir, dataRelativePath));
    }

    /// <summary>Имя вложения, когда источник имени не дал (Ctrl+V без имени).</summary>
    private static string FallbackName(string mime)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
        return mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? $"paste-{stamp}{ImageMimes.ExtensionFor(mime, "")}"
            : $"file-{stamp}";
    }
}
