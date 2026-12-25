namespace Shoggoth.Core.Agents;

/// <summary>
/// Идентификатор агента — короткий guid (8 hex-символов). Тулзы и сообщения
/// ссылаются на агентов по id (решение 2026-12-10, DESIGN.md §15).
/// </summary>
public readonly record struct AgentId(string Value)
{
    public static AgentId New() => new(Guid.NewGuid().ToString("N")[..8]);

    public override string ToString() => Value;

    // Сахар скриптов (фидбек agents_api): сравнение с id-строкой без .Value/ToString.
    // Явного приведения string → AgentId нет намеренно: имя, молча ставшее id, —
    // ловушка; операторы не расширяют типизацию, только сравнивают.
    public static bool operator ==(AgentId left, string right) => left.Value == right;

    public static bool operator !=(AgentId left, string right) => left.Value != right;
}