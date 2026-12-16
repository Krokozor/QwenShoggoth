namespace Shoggoth.Core.Llm;

/// <summary>
/// LLM-сервер вернул не-2xx HTTP-статус (волна 2, P2-4). Типизированное
/// исключение с кодом статуса: SlotManager различает клиентские ошибки
/// (4xx — вина запроса, не сервера) и серверные (5xx/сеть — отказ endpoint'а).
/// </summary>
public sealed class LlmHttpStatusException : Exception
{
    public int StatusCode { get; }

    /// <summary>
    /// Только для all_slots_busy на шлюзе. Ноль означает, что шлюз не указал
    /// паузу в секундах. Для прочих отказов, включая 429 движка, значение null.
    /// </summary>
    public TimeSpan? GatewayBusyRetryAfter { get; init; }

    public LlmHttpStatusException(int statusCode, string message)
        : base(message) => StatusCode = statusCode;

    /// <summary>
    /// 4xx кроме 408 (таймаут запроса) и 429 (rate-limit) — вина клиента
    /// (промпт не влез в контекст, кривой запрос). Не считается отказом сервера.
    /// </summary>
    public bool IsClientError =>
        StatusCode is >= 400 and < 500 and not 408 and not 429;

    /// <summary>
    /// 400 с сигнатурой переполнения контекста — триггер принудительной компакции
    /// и единственного повтора (DESIGN §16.1 «Overflow-retry строго один»,
    /// волна 2, P2-5).
    /// </summary>
    public bool IsContextOverflow =>
        StatusCode == 400
        && OverflowSignatures.Any(signature =>
            Message.Contains(signature, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] OverflowSignatures =
    [
        "context length",
        "maximum context",
        "context window",
        "context overflow",
        "prompt is too long",
        "too many tokens",
        "exceeds the maximum",
        "tokens exceed",
    ];
}

/// <summary>
/// Движок явно отклонил генерацию в уже открытом потоке. Повтор как при
/// потере соединения опасен даже до первого текстового фрагмента.
/// </summary>
public sealed class LlmStreamErrorException : HttpRequestException
{
    public LlmStreamErrorException(string message) : base(message) { }
}

/// <summary>
/// Стрим оборвался без finish_reason (волна 2, P2-5): частичный ответ не должен
/// молча становиться «финальным» — это сетевой сбой, а не завершение генерации.
/// </summary>
public sealed class LlmStreamTruncatedException : Exception
{
    public LlmStreamTruncatedException(string message) : base(message) { }
}

/// <summary>
/// Нет данных от LLM-сервера дольше idle-таймаута (волна 2, P2-6): зависший
/// стрим не должен держать слот вечно.
/// </summary>
public sealed class LlmStreamTimeoutException : Exception
{
    public LlmStreamTimeoutException(string message) : base(message) { }
}