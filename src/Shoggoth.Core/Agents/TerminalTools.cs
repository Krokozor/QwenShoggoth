using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Терминальные тулзы (DESIGN.md §4.3): завершают ход, слот снимается.
/// Цикл их не исполняет — эмитит TerminalToolCalledEvent, а маршрутизирует
/// супервайзер: report_done → канбан, ask_director → inbox директора,
/// send_message → inbox получателя.
/// </summary>
public static class TerminalTools
{
    public const string ReportDone = ToolNames.ReportDone;
    public const string AskDirector = ToolNames.AskDirector;
    public const string SendMessage = ToolNames.SendMessage;

    public static bool IsTerminal(string name) =>
        name is ReportDone or AskDirector or SendMessage;

    /// <summary>Определения, рекламируемые модели помимо реестра тулз.</summary>
    public static IReadOnlyList<ToolDefinition> Definitions { get; } =
    [
        new()
        {
            Name = ReportDone,
            Description = "Заверши задачу или ход. Передай отчёт в result — формат задан " +
                          "твоим профилем (ResultContract). После этого вызова ход завершён.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"result":{"type":"string","description":"Отчёт: что сделано, результаты, пути, предположения, что не вышло"}},"required":["result"]}""",
        },
        new()
        {
            Name = AskDirector,
            Description = "Спроси директора, если не хватает данных для продолжения. " +
                          "Ход завершится; ответ придёт новым сообщением.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"question":{"type":"string","description":"Вопрос директору: что случилось, что нужно"}},"required":["question"]}""",
        },
        new()
        {
            Name = SendMessage,
            Description = "Отправь сообщение другому агенту (по id или имени) или человеку. " +
                          "Ход завершится; сообщение попадёт в inbox получателя.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"to":{"type":"string","description":"Получатель: id или имя агента"},"text":{"type":"string","description":"Текст сообщения"}},"required":["to","text"]}""",
        },
    ];
}