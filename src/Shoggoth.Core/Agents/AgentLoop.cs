using System.Runtime.CompilerServices;
using System.Text;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Агентный цикл: стриминг → сборка assistant-сообщения → исполнение тулз → повтор
/// (DESIGN.md §4.3, §16.1). Завершается, когда: модель ответила без тулзов,
/// вызвана терминальная тулза или исчерпан лимит итераций.
/// Цикл не знает про канбан и директора — только эмитит события; маршрутизация
/// наделена супервайзеру (§3.3: рантайм — детерминированный код).
/// </summary>
public sealed class AgentLoop
{
    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentLoopRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var conversation = request.Conversation;
        var toolCallsExecuted = 0;

        for (var iteration = 0; iteration < request.MaxIterations; iteration++)
        {
            var llmRequest = new LlmRequest
            {
                Messages = conversation,
                Tools = request.Tools,
                Temperature = request.Temperature,
                MaxTokens = request.MaxTokens,
                TopP = request.TopP,
                TopK = request.TopK,
                PresencePenalty = request.PresencePenalty,
                FrequencyPenalty = request.FrequencyPenalty,
                RepetitionPenalty = request.RepetitionPenalty,
                MinP = request.MinP,
                Seed = request.Seed,
                ReasoningEffort = request.ReasoningEffort,
                ChatTemplateKwargs = BuildTemplateKwargs(request),
            };

            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var builders = new SortedDictionary<int, ToolCallBuilder>();

            await foreach (var chunk in request.Llm.StreamAsync(llmRequest, cancellationToken))
            {
                switch (chunk.Kind)
                {
                    case LlmChunkKind.ContentDelta:
                        var text = chunk.Text ?? string.Empty;
                        content.Append(text);
                        yield return new TokenEvent(text);
                        break;

                    case LlmChunkKind.ReasoningDelta:
                        var thought = chunk.Text ?? string.Empty;
                        reasoning.Append(thought);
                        yield return new ReasoningEvent(thought);
                        break;

                    case LlmChunkKind.ToolCallStart:
                        // Билдер создаём только при отсутствии и мержим id/name
                        // (волна 2, P3-12): сервер, продублировавший id/name в
                        // последующих дельтах одного вызова, не должен затирать
                        // накопленные аргументы.
                        if (!builders.TryGetValue(chunk.ToolCallIndex, out var callBuilder))
                        {
                            callBuilder = new ToolCallBuilder { Index = chunk.ToolCallIndex };
                            builders[chunk.ToolCallIndex] = callBuilder;
                        }

                        if (chunk.ToolCallId is not null)
                        {
                            callBuilder.Id = chunk.ToolCallId;
                        }

                        if (chunk.ToolCallName is not null)
                        {
                            callBuilder.Name = chunk.ToolCallName;
                        }

                        break;

                    case LlmChunkKind.ToolCallArguments:
                        if (builders.TryGetValue(chunk.ToolCallIndex, out var builder))
                        {
                            builder.Arguments.Append(chunk.ArgumentsDelta);
                        }
                        break;

                    case LlmChunkKind.Final:
                        if (chunk.Usage is { } usage)
                        {
                            yield return new TokenUsageEvent(usage);
                        }

                        break;
                }
            }

            // Loop guard: дедупликация в пределах одного сообщения ДО входа в разговор.
            var toolCalls = LoopGuard.RemoveDuplicates(
                builders.Values.Select(builder => builder.ToToolCall()).ToList());

            var message = new ChatMessage
            {
                Id = request.MessageIds.Next++,
                Role = ChatRole.Assistant,
                Content = content.ToString(),
                Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null,
            };
            foreach (var call in toolCalls)
            {
                message.ToolCalls.Add(call);
            }

            AddToConversation(request, message);
            yield return new AssistantMessageEvent(message);

            if (toolCalls.Count == 0)
            {
                // Модель ответила текстом — финальный ответ хода.
                yield return new AgentDoneEvent(message.Content);
                yield break;
            }

            for (var i = 0; i < toolCalls.Count; i++)
            {
                var call = toolCalls[i];
                if (TerminalTools.IsTerminal(call.Name))
                {
                    // Плейсхолдер-ответ, чтобы разговор оставался well-formed
                    // (модель видит, что вызов маршрутизирован, а не повис).
                    // Добиваем ВСЕ оставшиеся вызовы батча (волна 2, P1-1):
                    // assistant-сообщение уже имеет N tool_calls, и без ответов
                    // на все сервер отклонит следующий запрос (400). Терминальная
                    // тулза может быть не последней — Qwen-модели батчат вызовы
                    // в произвольном порядке.
                    AddToolResponse(request, call.Id, $"(call routed: {call.Name})");
                    for (var j = i + 1; j < toolCalls.Count; j++)
                    {
                        AddToolResponse(
                            request, toolCalls[j].Id,
                            "(пропущено: ход завершён терминальной тулзой)");
                    }

                    yield return new TerminalToolCalledEvent(call.Name, call.ArgumentsJson);
                    yield return new AgentDoneEvent(null);
                    yield break;
                }

                if (toolCallsExecuted >= request.MaxToolCalls)
                {
                    // Остальные вызовы получают ответ-заглушку: assistant-сообщение
                    // с tool_calls уже в разговоре, и без ответов на все вызовы
                    // сервер отклонит следующий запрос (400).
                    for (var j = i; j < toolCalls.Count; j++)
                    {
                        AddToolResponse(
                            request, toolCalls[j].Id,
                            "(пропущено: достигнут лимит вызовов за ход)");
                    }

                    yield return new AgentErrorEvent(
                        $"tool call limit reached ({request.MaxToolCalls})");
                    yield break;
                }

                yield return new ToolCallStartedEvent(call.Name, call.ArgumentsJson);
                string result;
                try
                {
                    result = request.ToolRegistry is null
                        ? $"Error: tool '{call.Name}' is not available"
                        : await request.ToolRegistry.ExecuteAsync(
                            call.Name, call.ArgumentsJson, request.Context, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Ход отменён (кнопка «отменить»): заглушки на текущий вызов
                    // и оставшиеся — разговор остаётся well-formed для следующего хода.
                    AddToolResponse(request, call.Id, "(отменено)");
                    for (var j = i + 1; j < toolCalls.Count; j++)
                    {
                        AddToolResponse(request, toolCalls[j].Id, "(отменено)");
                    }

                    throw;
                }
                catch (Exception ex)
                {
                    // Реестр сам превращает исключения в текст; сюда попадаем,
                    // если кастомный реестр пробросил — фиксируем как ошибку тулзы,
                    // чтобы не оставить tool_call без ответа.
                    result = $"Error: {ex.Message}";
                }

                AddToolResponse(request, call.Id, result);
                toolCallsExecuted++;
                yield return new ToolCallFinishedEvent(call.Name, result);
            }
        }

        yield return new AgentErrorEvent($"reached iteration limit ({request.MaxIterations})");
    }

    private static void AddToolResponse(
        AgentLoopRequest request,
        string toolCallId,
        string content) => AddToConversation(request, new ChatMessage
        {
            Id = request.MessageIds.Next++,
            Role = ChatRole.Tool,
            ToolCallId = toolCallId,
            Content = content,
        });

    /// <summary>
    /// Добавление в разговор под gate сессии (волна 2, P1-3): UI-читатели берут
    /// снимок под тем же локом, иначе перечисление List падает на конкурентной
    /// мутации. Gate может быть null (тесты/прямой запуск цикла).
    /// </summary>
    private static void AddToConversation(AgentLoopRequest request, ChatMessage message)
    {
        if (request.ConversationGate is { } gate)
        {
            lock (gate)
            {
                request.Conversation.Add(message);
            }
        }
        else
        {
            request.Conversation.Add(message);
        }
    }

    private sealed class ToolCallBuilder
    {
        public int Index { get; init; }

        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments { get; } = new();

        public ToolCall ToToolCall() => new()
        {
            Id = Id ?? $"call_{Index}",
            Name = Name ?? "unknown",
            ArgumentsJson = Arguments.Length > 0 ? Arguments.ToString() : "{}",
        };
    }

    /// <summary>chat_template_kwargs для llama.cpp/vLLM (enable/preserve_thinking).</summary>
    private static IReadOnlyDictionary<string, object>? BuildTemplateKwargs(AgentLoopRequest request)
    {
        Dictionary<string, object>? kwargs = null;
        if (request.EnableThinking is { } enable)
        {
            kwargs ??= [];
            kwargs["enable_thinking"] = enable;
        }

        if (request.PreserveThinking is { } preserve)
        {
            kwargs ??= [];
            kwargs["preserve_thinking"] = preserve;
        }

        return kwargs;
    }
}