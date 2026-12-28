using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Терминальные тулзы (DESIGN.md §4.3): завершают ход, слот снимается.
/// Цикл их не исполняет — эмитит TerminalToolCalledEvent, а маршрутизирует
/// супервайзер: send_message → inbox получателя; wait_for_answer → суспензия
/// ожидания подчинённого (слот освобождается, ожидание персистится, wake —
/// при отчёте цели, её ошибке, убийстве или таймауте). Чистовой текст хода
/// (модель ответила без тулз) маршрутизирует начальству RouteFinalText
/// (DIRECTOR_PROTOCOL, волна 1) — report_done/ask_director удалены.
///
/// Определения строятся из [Tool]/[ToolParameter]-атрибутов через ToolSchema.From
/// (конвенция TOOL_EXPANSION: схема — кодом, не ручная JSON-строка — баговый класс).
/// Сами тулзы циклом НЕ исполняются, поэтому классы-носители [Tool] нужны только
/// для генерации ToolDefinition; исполнение/маршрутизация — по имени (IsTerminal).
/// </summary>
public static class TerminalTools
{
    public const string SendMessage = ToolNames.SendMessage;
    public const string WaitForAnswer = ToolNames.WaitForAnswer;

    public static bool IsTerminal(string name) =>
        name == SendMessage || name == WaitForAnswer;

    /// <summary>Определения, рекламируемые модели помимо реестра тулз.</summary>
    public static IReadOnlyList<ToolDefinition> Definitions { get; } =
    [
        ToolSchema.From<SendMessageTool>(),
        ToolSchema.From<WaitForAnswerTool>(),
    ];
}

/// <summary>
/// send_message: адресное сообщение другому агенту. Терминальная — ход завершается,
/// сообщение падает в inbox получателя. [Tool]-носитель — только для генерации схемы.
/// </summary>
[Tool(ToolNames.SendMessage,
    "Send an addressed message to ANOTHER AGENT. Recipient: agent id, name, " +
    "or «agent:{id}» actor format (as in incoming «[сообщение от agent:{id}]» " +
    "prefixes). Unknown recipient → the message is dropped and you get a " +
    "notification. The turn ends; the message lands in the recipient's inbox. " +
    "To answer your boss (who spawned you) no tool is needed: your clean final " +
    "text of the turn is routed to them automatically.")]
public class SendMessageTool
{
    public class Args
    {
        [ToolParameter("Recipient: agent id, name, or «agent:{id}»", Required = true)]
        public string To { get; set; } = "";

        [ToolParameter("Message text", Required = true)]
        public string Text { get; set; } = "";
    }
}

/// <summary>
/// wait_for_answer: суспензия хода в ожидании подчинённого (слот освобождается,
/// подчинённый может его занять — иначе дедлок на однослотовом сервере).
/// Терминальная — ход завершается без отчёта начальству. [Tool]-носитель — только
/// для генерации схемы; вызов перехватывает цикл по имени (IsTerminal).
/// </summary>
[Tool(ToolNames.WaitForAnswer,
    "Suspend this turn and wait for a SUBORDINATE agent (one you spawned, directly or indirectly) to finish. " +
    "The turn ends WITHOUT reporting to your boss and the server slot is released, so the subordinate can take the slot. " +
    "You are woken when the subordinate reports, fails, is killed, or the timeout expires; then start a new turn and report to your boss. " +
    "Do NOT use shell sleep or polling for this — that keeps the slot occupied and deadlocks a single-slot server. " +
    "Use this only after delegating work to the subordinate (spawn_agent / send_to_agent).")]
public class WaitForAnswerTool
{
    public class Args
    {
        [ToolParameter("Subordinate agent id, name, or «agent:{id}»", Required = true)]
        public string Agent { get; set; } = "";

        [ToolParameter("Max seconds to wait (default 300, clamped 10..3600)")]
        public int? TimeoutSeconds { get; set; }
    }
}
