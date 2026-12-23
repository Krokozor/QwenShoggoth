using System.Text.Json.Serialization;

namespace Shoggoth.Core.Background;

/// <summary>
/// Wire-контракт payload'а джобы «kanban-beautify» (BACKGROUND_JOBS.md): UI
/// (KanbanV2/TaskDetailsV2) сериализует его и ставит джобу в очередь,
/// <see cref="V2KanbanBeautifyJobType"/> её читает. Имена свойств закреплены
/// [JsonPropertyName]: camelCase-формат переживает рестарты (джобы лежат в
/// data/background/) и снос V1-канбана — смена формата осиротела бы уже
/// стоящие в очереди джобы.
/// </summary>
public sealed class BeautifyPayload
{
    [JsonPropertyName("cardId")]
    public int CardId { get; set; }

    [JsonPropertyName("instruction")]
    public string Instruction { get; set; } = "";

    /// <summary>Имя файла версии — база генерации (реролл «этого варианта»). Null — активная версия.</summary>
    [JsonPropertyName("baseVersion")]
    public string? BaseVersion { get; set; }

    [JsonPropertyName("reroll")]
    public bool Reroll { get; set; }
}