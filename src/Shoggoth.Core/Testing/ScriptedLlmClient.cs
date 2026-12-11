using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Testing;

/// <summary>
/// Скриптованный источник LLM для тестов и офлайн-сценариев харнесса
/// (DESIGN.md §16.18): очередь ответов, каждый ответ выдаётся чанками
/// (имитируя стриминг). Записывает все запросы — удобно для ассертов.
/// Флаги gate/abort (детерминированная отмена и обрыв стрима) — Phase 1,
/// когда появится цикл агента.
/// </summary>
public sealed class ScriptedLlmClient : ILlmClient, ITokenCounter
{
    private readonly Queue<ScriptedResponse> _responses = new();

    /// <summary>Все полученные запросы (по порядку).</summary>
    public List<LlmRequest> Requests { get; } = [];

    /// <summary>
    /// Точный счёт токенов для /tokenize-гварда компакции (ITokenCounter).
    /// Null (дефолт) — «сервер без счётчика»: гвард падает на chars/4.
    /// </summary>
    public int? TokenCount { get; set; }

    /// <summary>Тексты, переданные в CountTokensAsync (для ассертов).</summary>
    public List<string> CountedTexts { get; } = [];

    public Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default)
    {
        CountedTexts.Add(text);
        return Task.FromResult(TokenCount);
    }

    /// <summary>Добавить текстовый ответ (выдаётся чанками).</summary>
    public ScriptedLlmClient EnqueueText(params string[] chunks)
    {
        _responses.Enqueue(new ScriptedResponse { ContentChunks = chunks });
        return this;
    }

    /// <summary>Ответ с предшествующими размышлениями (reasoning_content).</summary>
    public ScriptedLlmClient EnqueueReasoning(string reasoning, params string[] chunks)
    {
        _responses.Enqueue(new ScriptedResponse
        {
            Reasoning = reasoning,
            ContentChunks = chunks,
        });
        return this;
    }

    /// <summary>Добавить ответ с tool-вызовом (аргументы выдаются кусками).</summary>
    public ScriptedLlmClient EnqueueToolCall(string name, string argumentsJson, string? id = null)
    {
        _responses.Enqueue(new ScriptedResponse
        {
            ToolCall = (id ?? $"call_{_responses.Count + 1}", name, argumentsJson),
        });
        return this;
    }

    /// <summary>
    /// Ответ с текстом И tool-вызовом в одной итерации (текст — перед вызовом,
    /// как у реальных моделей): «публичный ответ» между тулзами.
    /// </summary>
    public ScriptedLlmClient EnqueueTextWithToolCall(
        string text,
        string name,
        string argumentsJson,
        string? id = null)
    {
        _responses.Enqueue(new ScriptedResponse
        {
            ContentChunks = [text],
            ToolCall = (id ?? $"call_{_responses.Count + 1}", name, argumentsJson),
        });
        return this;
    }

    /// <summary>Добавить текстовый ответ с конкретным расходом токенов (тесты учёта).</summary>
    public ScriptedLlmClient EnqueueTextWithUsage(LlmUsage usage, params string[] chunks)
    {
        _responses.Enqueue(new ScriptedResponse { ContentChunks = chunks, Usage = usage });
        return this;
    }

    public IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        if (_responses.Count == 0)
        {
            throw new InvalidOperationException(
                "ScriptedLlmClient: в очереди больше нет скриптованных ответов");
        }

        return EnumerateAsync(_responses.Dequeue(), cancellationToken);
    }

    private static async IAsyncEnumerable<LlmChunk> EnumerateAsync(
        ScriptedResponse response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(response.Reasoning))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ReasoningDelta,
                Text = response.Reasoning,
            };
        }

        foreach (var chunk in response.ContentChunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = chunk };
        }

        if (response.ToolCall is { } toolCall)
        {
            var (id, name, arguments) = toolCall;
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.ToolCallStart,
                ToolCallIndex = 0,
                ToolCallId = id,
                ToolCallName = name,
            };
            foreach (var fragment in Chunkify(arguments, 16))
            {
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.ToolCallArguments,
                    ToolCallIndex = 0,
                    ArgumentsDelta = fragment,
                };
            }

            yield return Final("tool_calls", response.Usage);
            yield break;
        }

        yield return Final("stop", response.Usage);
    }

    private static LlmChunk Final(string finishReason, LlmUsage? usage = null) => new()
    {
        Kind = LlmChunkKind.Final,
        Usage = usage ?? new LlmUsage(0, 0),
        FinishReason = finishReason,
    };

    private static IEnumerable<string> Chunkify(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    public sealed class ScriptedResponse
    {
        public string[] ContentChunks { get; init; } = [];

        /// <summary>Размышления перед контентом (ReasoningDelta-чанк).</summary>
        public string Reasoning { get; init; } = "";

        /// <summary>(id, имя тулзы, JSON аргументов).</summary>
        public (string Id, string Name, string ArgumentsJson)? ToolCall { get; init; }

        /// <summary>Расход токенов для Final-чанка (null → 0/0).</summary>
        public LlmUsage? Usage { get; init; }
    }
}