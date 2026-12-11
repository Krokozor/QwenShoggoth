namespace Shoggoth.Core.Llm;

/// <summary>
/// Серверный счётчик токенов (llama.cpp /tokenize, vLLM /tokenize) — QP-паттерн
/// точного бюджета (ContextMaintenance.EnsureBudgetAsync): гвард компакции
/// сравнивает окно сервера с ТОЧНЫМ размером следующего промпта, а не с оценкой
/// chars/4. Опциональная возможность клиента: без неё гвард деградирует до
/// chars/4 (фолбэк DESIGN §16.5).
/// </summary>
public interface ITokenCounter
{
    /// <summary>
    /// Точное число токенов текста по версии сервера. Null — сервер не поддерживает
    /// счётчик (404/405/501, сеть, unexpected-формат): вызывающий падает на chars/4.
    /// Отмена (cancellationToken) — НЕ глотается.
    /// </summary>
    Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default);
}
