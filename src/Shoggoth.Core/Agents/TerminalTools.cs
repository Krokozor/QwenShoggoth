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
            Description = "Отправь сообщение другому агенту (по id или имени) или человеку. " +
                          "Ход завершится; сообщение попадёт в inbox получателя.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"to":{"type":"string","description":"Получатель: id или имя агента"},"text":{"type":"string","description":"Текст сообщения"}},"required":["to","text"]}""",
        },
        new()
        {
            Name = ToolNames.AskHuman,
            Description = "Только директор. Запросить у человека решение по активной карточке. " +
                "Укажи ID задачи, вопрос, 2–5 вариантов, рекомендацию и последствия. " +
                "Ход завершится. Ответ или отказ придёт во входящие. До ответа не считай решение принятым.",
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