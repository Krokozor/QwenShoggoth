using System.Text.Json.Serialization;

namespace Shoggoth.Core.Background;

/// <summary>
/// Wire-контракт payload'а джобы «kanban-beautify» (BACKGROUND_QUEUE.md §7): UI
/// (KanbanV2/TaskDetailsV2) сериализует его и ставит джобу в очередь,
/// <see cref="V2KanbanBeautifyJobType"/> её читает (producer'ов два: страницы
/// канбана и recovery-шаг Program.cs). Имена свойств закреплены
/// [JsonPropertyName] (camelCase): producer и consumer делят один тип,
/// контракт зафиксирован тестами (BeautifyPayloadContractTests).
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