namespace Shoggoth.Core.Llm;

/// <summary>
/// Опциональный зонд сервера: реальный n_ctx (llama.cpp /props). Бюджет-гвард
/// компакции берёт окно как min(настроенное, реальное) (QP EffectiveContextSize);
/// без зонда или без /props — настроенное значение.
/// </summary>
public interface IContextProber
{
    /// <summary>Реальный n_ctx сервера; null — неизвестен (не llama.cpp / сеть).</summary>
    Task<int?> ProbeContextTokensAsync(CancellationToken cancellationToken = default);
}
