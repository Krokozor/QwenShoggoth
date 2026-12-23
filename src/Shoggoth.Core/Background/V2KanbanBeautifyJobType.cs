using System.Text;
using System.Text.Json;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Background;

/// <summary>
/// Бьютифай описания карточки V2 (KANBAN_V2.md §4): вспомогательная модель
/// перерабатывает активную версию (или указанную базу при реролле), результат
/// сохраняется новой версией в `versions/` и делается активной.
/// </summary>
public sealed class V2KanbanBeautifyJobType : IBackgroundJobType
{
    public const string TypeId = "kanban-beautify";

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
        if (_kanban.Find(payload.CardId) is null)
        {
            throw new InvalidOperationException($"Карточка {payload.CardId} не найдена");
        }

        var baseText = previousOutput;
        if (stepIndex == 0)
        {
            baseText = payload.BaseVersion is { } baseFile
                ? _kanban.ReadDescriptionVersion(payload.CardId, baseFile)
                : _kanban.ReadActiveDescription(payload.CardId) ?? "";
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
            author: endpointId,
            jobId: job.Id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Авто-сверка: есть ли у карточки версия, созданная этой джобой (тот же
    /// <see cref="BeautifyPayload"/>.CardId + <see cref="BackgroundJob.Id"/> в
    /// <see cref="DescriptionVersion.JobId"/>). Скрытые версии тоже считаются
    /// «сохранённым результатом» (джоба отработала; скрытие — отдельное действие
    /// пользователя), но навигатор их не воскрешает. Битый payload / отсутствующая
    /// карточка → <c>null</c> (авто-сверка недоступна, джоба остаётся на ручную
    /// проверку).
    /// </summary>
    public bool? TryConfirmStoredResult(BackgroundJob job)
    {
        try
        {
            var payload = Parse(job.PayloadJson);
            if (payload.CardId == 0)
            {
                return null; // payload без карточки — сверять нечего
            }

            return _kanban.ListDescriptionVersions(payload.CardId)
                .Any(v => v.JobId == job.Id);
        }
        catch (InvalidOperationException)
        {
            return null; // карточка не найдена/недоступна — без авто-сверки
        }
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

    /// <summary>
    /// Id карточки для бьютифай-джобы (для UI: «какая карточка»). Null — не
    /// бьютифай, либо битый payload / карточка не указана.
    /// </summary>
    public static int? TaskIdFor(BackgroundJob job)
    {
        if (job.Type != TypeId)
        {
            return null;
        }

        var payload = Parse(job.PayloadJson);
        return payload.CardId == 0 ? null : payload.CardId;
    }

    /// <summary>
    /// Последняя джоба бьютифая карточки — статус-бейдж на карточке
    /// (KanbanV2/TaskDetailsV2). Чужие типы и битые payload'ы пропускаются;
    /// payload'ы старых и новых записей парсятся одним <see cref="BeautifyPayload"/>.
    /// </summary>
    public static BackgroundJob? LatestForCard(IReadOnlyList<BackgroundJob> jobs, int cardId)
    {
        BackgroundJob? found = null;
        foreach (var job in jobs)
        {
            if (job.Type != TypeId)
            {
                continue;
            }

            BeautifyPayload payload;
            try
            {
                payload = JsonSerializer.Deserialize<BeautifyPayload>(job.PayloadJson, DomainJson.Options)
                          ?? new BeautifyPayload();
            }
            catch (JsonException)
            {
                continue;
            }

            if (payload.CardId != cardId)
            {
                continue;
            }

            if (found is null || job.CreatedAt > found.CreatedAt)
            {
                found = job;
            }
        }

        return found;
    }
}
