using Shoggoth.Core.Board;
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
            Description = "Send an addressed message to ANOTHER AGENT. Recipient: agent id, name, " +
                          "or «agent:{id}» actor format (as in incoming «[сообщение от agent:{id}]» " +
                          "prefixes). Unknown recipient → the message is dropped and you get a " +
                          "notification. The turn ends; the message lands in the recipient's inbox. " +
                          "To answer your boss (who spawned you) no tool is needed: your clean final " +
                          "text of the turn is routed to them automatically.",
            ParametersJsonSchema =
                """{"type":"object","properties":{"to":{"type":"string","description":"Recipient: agent id, name, or «agent:{id}»"},"text":{"type":"string","description":"Message text"}},"required":["to","text"]}""",
        },
        new()
        {
            Name = ToolNames.AskHuman,
            Description = "Director only. Ask the human one or more questions (a survey). " +
                $"Each question has a short header, the question text, and {AskHumanPayload.MinOptions}-{AskHumanPayload.MaxOptions} options with a label " +
                "and an optional description; set multiple=true to allow picking several options. " +
                "Put your recommendation and the consequences into the question text or option " +
                "descriptions. The turn ends. The answers - or an explicit refusal - arrive in your " +
                "inbox; use them to plan (create/update cards as needed). Do not treat the decision " +
                "as made until the answer arrives.",
            // Лимиты — из AskHumanPayload (единый источник со валидатором),
            // иначе схема и валидатор разъедутся.
            ParametersJsonSchema = $$"""
                {
                  "type":"object",
                  "properties":{
                    "questions":{
                      "type":"array","minItems":{{AskHumanPayload.MinQuestions}},"maxItems":{{AskHumanPayload.MaxQuestions}},
                      "items":{
                        "type":"object",
                        "properties":{
                          "header":{"type":"string","maxLength":{{AskHumanPayload.HeaderMaxChars}}},
                          "question":{"type":"string","maxLength":{{AskHumanPayload.QuestionMaxChars}}},
                          "options":{
                            "type":"array","minItems":{{AskHumanPayload.MinOptions}},"maxItems":{{AskHumanPayload.MaxOptions}},
                            "items":{
                              "type":"object",
                              "properties":{
                                "label":{"type":"string","maxLength":{{AskHumanPayload.LabelMaxChars}}},
                                "description":{"type":"string","maxLength":{{AskHumanPayload.OptionDescriptionMaxChars}}}
                              },
                              "required":["label"]
                            }
                          },
                          "multiple":{"type":"boolean"}
                        },
                        "required":["header","question","options"]
                      }
                    }
                  },
                  "required":["questions"]
                }
                """,
        },
    ];
}