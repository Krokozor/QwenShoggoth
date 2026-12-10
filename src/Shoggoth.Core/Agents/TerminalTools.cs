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
        name is SendMessage;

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
    ];
}