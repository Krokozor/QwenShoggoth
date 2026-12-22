using System.Text;
using System.Text.Json;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Background;

/// <summary>
/// Бьютифай описания карточки V2 (KANBAN_V2.md §4): вспомогательная модель
/// перерабатывает активную версию (или указанную базу при реролле), результат
/// сохраняется новой версией в `versions/` и делается активной. Аналог
/// <see cref="KanbanBeautifyJobType"/> для V1.
/// </summary>
public sealed class V2KanbanBeautifyJobType : IBackgroundJobType
{
    public const string TypeId = "kanban-v2-beautify";

    private readonly V2KanbanService _kanban;

    public V2KanbanBeautifyJobType(V2KanbanService kanban) => _kanban = kanban;

    public string Id => TypeId;

    public string DisplayName => "Бьютифай карточки V2";

    public string BuildPrompt(
        BackgroundJob job,
        int stepIndex,
        BackgroundJobStep step,
        string previousOutput,
        BackgroundJobTypeOptions options)
    {
        var payload = Parse(job.PayloadJson);
        var card = _kanban.Find(payload.CardId)
                   ?? throw new InvalidOperationException($"Карточка {payload.CardId} не найдена");

        var baseText = previousOutput;
        if (stepIndex == 0)
        {
            baseText = payload.BaseVersion is { } baseFile
                ? _kanban.ReadDescriptionVersion(payload.CardId, baseFile)
                : _kanban.ReadActiveDescription(payload.CardId) ?? "";
            job.DescriptionRevision = card.Revision;
            job.DescriptionSourceId = payload.BaseVersion ?? card.ActiveDescription;
        }

        var sb = new StringBuilder();
        var instruction = !string.IsNullOrWhiteSpace(step.Instruction)
            ? step.Instruction
            : payload.Instruction;
        if (!string.IsNullOrWhiteSpace(instruction))
        {
            sb.AppendLine("Instruction:");
            sb.AppendLine(instruction.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("Text to rework:");
        sb.AppendLine(baseText);
        sb.AppendLine();
        sb.AppendLine("Output only the reworked text - no explanations, quotes or prefixes.");
        return sb.ToString();
    }

    public Task ApplyAsync(
        BackgroundJob job,
        string output,
        string? endpointId = null,
        CancellationToken cancellationToken = default)
    {
        var payload = Parse(job.PayloadJson);
        _kanban.AddDescriptionVersion(
            payload.CardId,
            output.Trim(),
            Actors.Background,
            payload.Reroll ? "reroll" : "beautify",
            makeActive: true,
            author: endpointId);
        return Task.CompletedTask;
    }

    private static BeautifyPayload Parse(string payloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize<BeautifyPayload>(payloadJson, DomainJson.Options)
                   ?? new BeautifyPayload();
        }
        catch (JsonException)
        {
            return new BeautifyPayload();
        }
    }

    private sealed class BeautifyPayload
    {
        public int CardId { get; set; }

        public string Instruction { get; set; } = "";

        /// <summary>Имя файла версии — база генерации (реролл «этого варианта»). Null — активная версия.</summary>
        public string? BaseVersion { get; set; }

        public bool Reroll { get; set; }
    }
}
