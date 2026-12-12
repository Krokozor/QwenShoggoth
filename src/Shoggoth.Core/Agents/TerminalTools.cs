using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Терминальные тулзы (DESIGN.md §4.3): завершают ход, слот снимается.
/// Цикл их не исполняет — эмитит TerminalToolCalledEvent, а маршрутизирует
/// супервайзер: send_message → inbox получателя. Чистовой текст хода (модель
/// ответила без тулз) маршрутизирует начальству RouteFinalText
/// (DIRECTOR_PROTOCOL, волна 1) — report_done/ask_director удалены.
/// </summary>
public static class TerminalTools
{
    public const string SendMessage = ToolNames.SendMessage;

    public static bool IsTerminal(string name) =>
        name is SendMessage or ToolNames.AskHuman;

    /// <summary>Определения, рекламируемые модели помимо реестра тулз.</summary>
    public static IReadOnlyList<ToolDefinition> Definitions { get; } =
    [
        new()
        {
            Name = SendMessage,
            Description = "Send a message to another agent (by id or name) or to the human. " +
                          "The turn ends; the message lands in the recipient's inbox.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"to":{"type":"string","description":"Recipient: agent id or name"},"text":{"type":"string","description":"Message text"}},"required":["to","text"]}""",
        },
        new()
        {
            Name = ToolNames.AskHuman,
            Description = "Director only. Ask the human for a decision on the active card. " +
                "Include the task id, the question, 2-5 options, your recommendation and the " +
                "consequences. The turn ends. The answer or refusal arrives in your inbox. " +
                "Do not treat the decision as made until the answer arrives.",
            ParametersJsonSchema = """
                {
                  "type":"object",
                  "properties":{
                    "task":{"type":"string"},
                    "question":{"type":"string","maxLength":1000},
                    "options":{"type":"array","minItems":2,"maxItems":5,"items":{"type":"string","maxLength":300}},
                    "recommendation":{"type":"string","maxLength":500},
                    "impact":{"type":"string","maxLength":1000}
                  },
                  "required":["task","question","options","recommendation","impact"]
                }
                """,
        },
    ];
}