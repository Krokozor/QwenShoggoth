using Shoggoth.Core.Chat;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Loop guard (DESIGN.md §16.1, QP v3): дедупликация tool-вызовов в пределах
/// ОДНОГО assistant-сообщения. Первое вхождение остаётся, последующие вырезаются.
/// Область — строго одно сообщение: легитимный повтор того же вызова в другом
/// сообщении — не луп (инцидент QP 2026-11-12: per-turn набор вырезал kill+restart).
/// Упрощение Phase 1: точное сравнение (name, arguments); канонизация порядка
/// ключей аргументов — позже.
/// </summary>
public static class LoopGuard
{
    public static IReadOnlyList<ToolCall> RemoveDuplicates(IReadOnlyList<ToolCall> calls)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<ToolCall>(calls.Count);
        foreach (var call in calls)
        {
            if (seen.Add(call.Name + "\n" + call.ArgumentsJson))
            {
                kept.Add(call);
            }
        }

        return kept.Count == calls.Count ? calls : kept;
    }
}