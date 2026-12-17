namespace Shoggoth.Core.Llm;

/// <summary>
/// Последний звено цепочки семплера «агент → профиль → сервер → дефолт»:
/// рекомендуемые параметры Qwen4 (карточка HF Qwen/Qwen4-35B-A3B, режим
/// размышления). Применяются в BuildPayload, когда ни оверрайд агента, ни
/// профиль, ни профиль сервера значения не задали.
/// </summary>
public static class SamplingDefaults
{
    public const double Temperature = 1.0;
    public const double TopP = 0.95;
    public const int TopK = 20;
    public const double MinP = 0.0;
    public const double PresencePenalty = 0.0;
    public const double RepetitionPenalty = 1.0;
}
