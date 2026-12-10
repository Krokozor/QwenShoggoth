namespace Shoggoth.Core.Llm;

/// <summary>
/// LLM-клиент только над v1/chat/completions (DESIGN.md §15, решение владельца
/// 2026-12-10): стрим-запрос, поток чанков. Никаких /tokenize, /props.
/// Фабрика Func&lt;endpoint, ILlmClient&gt; инжектится в цикл агента;
/// фейк — <see cref="Testing.ScriptedLlmClient"/> (очередь ответов),
/// а не HTTP-перехват (DESIGN.md §16.18).
/// </summary>
public interface ILlmClient
{
    IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default);
}