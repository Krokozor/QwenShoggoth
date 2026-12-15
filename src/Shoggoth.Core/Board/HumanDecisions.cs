using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Board;

/// <summary>Вариант ответа: короткая метка и пояснение (что означает выбор).</summary>
public sealed record SurveyOption(string Label, string? Description);

/// <summary>
/// Один вопрос опросника: заголовок (короткая метка), полный текст, варианты ответа
/// и признак множественного выбора («выбери один» vs «выбери подходящие»).
/// </summary>
public sealed record SurveyQuestion(string Header, string Question, SurveyOption[] Options, bool Multiple);

/// <summary>
/// Опросник — один или несколько вопросов. Не привязан к карточке канбана: ответ —
/// вход для планирования, а не мутация доски. Директор сам решает, что с ним делать
/// (создать/править карточку, просто продолжить).
/// </summary>
public sealed record DecisionRequest(SurveyQuestion[] Questions);

/// <summary>Открытый опросник принадлежит автору (директору), а не текущему директору.</summary>
public sealed record HumanDecision(Guid Id, string Agent, DecisionRequest Request)
{
    public static IReadOnlyList<HumanDecision> Pending(IReadOnlyList<DomainEvent> history)
    {
        var pending = new Dictionary<Guid, HumanDecision>();
        foreach (var ev in history)
        {
            try
            {
                if (ev.Type == DomainEventTypes.DecisionAsked)
                {
                    var question = JsonSerializer.Deserialize<HumanDecision>(ev.PayloadJson, DomainJson.Options);
                    // Старые записи (до редизайна) имеют другую форму Request — молча пропускаем.
                    if (question?.Request is { Questions.Length: > 0 })
                        pending[question.Id] = question;
                    continue;
                }

                if (ev.Type != DomainEventTypes.DecisionAnswered) continue;

                using var doc = JsonDocument.Parse(ev.PayloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && Guid.TryParse(id.GetString(), out var answered))
                    pending.Remove(answered);
            }
            catch (JsonException)
            {
                // Частично записанная строка не должна скрыть остальные вопросы.
            }
        }

        return pending.Values.ToArray();
    }
}

/// <summary>
/// Валидация аргументов ask_human. Null — опросник корректен; иначе текст ошибки,
/// который увидит модель. Используется циклом агента (до маршрутизации терминала —
/// чтобы кривые аргументы стали результатом тулзы, а не смертью хода) и
/// <see cref="KanbanService.AskHuman"/> (страховка при прямом вызове).
/// </summary>
public static class AskHumanPayload
{
    // Лимиты опросника — единый источник правды: схему ask_human генерирует
    // TerminalTools из этих же констант, валидация ниже проверяет их же.
    // Разъезжаться схемы и валидатору не должны (иначе модель шлёт «валидное»
    // по схеме, а валидатор отклоняет).

    /// <summary>Границы числа вопросов в опроснике.</summary>
    public const int MinQuestions = 1;
    public const int MaxQuestions = 5;

    /// <summary>Границы числа вариантов ответа в вопросе.</summary>
    public const int MinOptions = 2;
    public const int MaxOptions = 6;

    /// <summary>Лимиты символов полей: заголовок, текст вопроса, метка и описание варианта.</summary>
    public const int HeaderMaxChars = 60;
    public const int QuestionMaxChars = 1000;
    public const int LabelMaxChars = 80;
    public const int OptionDescriptionMaxChars = 300;

    public static string? Validate(string? json)
    {
        DecisionRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DecisionRequest>(json ?? "{}", DomainJson.Options);
        }
        catch (JsonException)
        {
            return "ask_human: аргументы — не JSON-объект с полем questions (массив вопросов).";
        }

        var questions = request?.Questions;
        static bool Invalid(string? s, int max) => string.IsNullOrWhiteSpace(s) || s.Length > max;

        if (questions is not { Length: >= MinQuestions and <= MaxQuestions })
            return $"ask_human: укажите от {MinQuestions} до {MaxQuestions} вопросов в поле questions.";

        foreach (var q in questions)
        {
            if (q is null || Invalid(q.Header, HeaderMaxChars) || Invalid(q.Question, QuestionMaxChars))
                return $"ask_human: в каждом вопросе обязательны header (до {HeaderMaxChars} символов) и question (до {QuestionMaxChars}).";
            if (q.Options is not { Length: >= MinOptions and <= MaxOptions })
                return $"ask_human: в каждом вопросе должно быть {MinOptions}–{MaxOptions} вариантов (options).";
            if (q.Options.Any(o => o is null || Invalid(o.Label, LabelMaxChars) || o.Description is { Length: > OptionDescriptionMaxChars }))
                return $"ask_human: у каждого варианта обязательна label (до {LabelMaxChars} символов), description — до {OptionDescriptionMaxChars}.";
            if (q.Options.Select(o => o.Label.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != q.Options.Length)
                return "ask_human: label вариантов должны быть различными.";
        }

        return null;
    }
}

public sealed partial class KanbanService
{
    internal void AskHuman(AgentId agent, string json)
    {
        if (AskHumanPayload.Validate(json) is { } error)
            throw new InvalidOperationException(error);

        var request = JsonSerializer.Deserialize<DecisionRequest>(json, DomainJson.Options)!;
        lock (_gate)
        {
            var asked = new DomainEvent
            {
                Type = DomainEventTypes.DecisionAsked,
                Actor = Actors.Agent(agent.Value),
                PayloadJson = JsonSerializer.Serialize(new HumanDecision(Guid.NewGuid(), agent.Value, request), DomainJson.Options),
            };
            _events.Append(asked);
            // USER_ATTENTION: вопрос человеку — сигнал «посмотри на меня».
            // Время — из события журнала (issue #51), живой путь и restore совпадают.
            Attention?.Record(agent.Value, AttentionSignalKind.Question, request.Questions[0].Question, asked.Timestamp);
        }
    }

    // Один lock с Move/Assign/Update. Между проверкой и записью ответа не может
    // вклиниться второй ответ из другой вкладки.
    internal bool AnswerDecision(Guid id, Action<HumanDecision> deliver)
    {
        lock (_gate)
        {
            var pending = HumanDecision.Pending(_events.Read()).FirstOrDefault(q => q.Id == id);
            if (pending is null) return false;
            deliver(pending);
            ConfirmDecision(id);
            return true;
        }
    }

    internal void ConfirmDecision(Guid id) => _events.Append(new DomainEvent
    {
        Type = DomainEventTypes.DecisionAnswered,
        Actor = Actors.Human,
        PayloadJson = JsonSerializer.Serialize(new { id }),
    });
}
