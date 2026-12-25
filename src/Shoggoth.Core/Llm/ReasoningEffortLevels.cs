namespace Shoggoth.Core.Llm;

/// <summary>
/// Лестница «усилия размышления» — единый источник списка уровней (редактор
/// цепочки, профиль сервера, оверрайд в комповере, валидация ModelProfile).
/// Значение уходит на wire как есть (reasoning_effort); какие уровни поддерживает
/// конкретный сервер — его забота: неизвестное значение отклонит сервер, а не мы.
/// </summary>
public static class ReasoningEffortLevels
{
    /// <summary>Полная лестница, от самого лёгкого к самому тяжёлому.</summary>
    public static readonly string[] All = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    /// <summary>Известный ли это уровень? null/"" — «не задано», тоже валидно.</summary>
    public static bool IsKnown(string? value) => value is null or "" || Array.IndexOf(All, value) >= 0;
}