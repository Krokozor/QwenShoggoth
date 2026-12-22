using Shoggoth.Core.Projects;

namespace Shoggoth.Host;

/// <summary>
/// HTTP API канбана V2 (KANBAN_V2.md): раздача файлов вложений. Вложения —
/// пространство ФС (папка `attachments/` карточки), эндпоинт только отдаёт
/// байты для смотрелки/скачивания в UI; запись идёт через сервис (тулзы,
/// модалка), не через HTTP.
/// </summary>
public static partial class Api
{
    private static void MapBoardV2Api(WebApplication app, ProjectRegistry projects)
    {
        // Файл вложения карточки: смотрелка (<img>) и скачивание (<a download>).
        // Имя файла санитизируется в сервисе (Path.GetFileName), traversal отсечён.
        app.MapGet("/api/board-v2/cards/{cardId:int}/attachments/{fileName}", (
            int cardId, string fileName, ProjectRegistry projects) =>
        {
            var p = projects.Active;
            if (p?.KanbanV2 is null)
            {
                return NoProject();
            }

            var bytes = p.KanbanV2.ReadAttachment(cardId, fileName);
            if (bytes is null)
            {
                return Results.NotFound();
            }

            // Картинки — с реальным MIME (иначе <img> не покажет); остальное —
            // octet-stream (скачается, а не притворится тем, чем не является).
            return Results.File(bytes, ContentTypeForImage(fileName));
        });
    }
}