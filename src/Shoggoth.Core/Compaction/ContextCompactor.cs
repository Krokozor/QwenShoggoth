using System.Text;
using System.Text.RegularExpressions;
using Shoggoth.Core.Chat;

namespace Shoggoth.Core.Compaction;

/// <summary>Параметры компакции (DESIGN.md §16.5).</summary>
public sealed class CompactionOptions
{
    /// <summary>
    /// Порог оценки токенов для запуска компакции, когда окно сервера НЕизвестно
    /// (ContextLimit=0). Оценка — chars/4: серверных счётчиков может не быть.
    /// При известном ContextLimit действует бюджет-гвард QP
    /// (см. <see cref="ReserveTokens"/>), а не этот порог.
    /// </summary>
    public int MaxEstimatedTokens { get; set; } = 24000;

    /// <summary>
    /// Резерв свободного контекста для бюджет-гварда (QP ContextCompactor.
    /// CompactionReserveTokens): компакция, когда свободного места не хватает
    /// на генерацию (MaxTokens профиля) плюс этот запас на служебные LLM-вызовы
    /// (суммаризация сегмента, слияние слоёв).
    /// </summary>
    public int ReserveTokens { get; set; } = 1000;

    /// <summary>
    /// Доля хвоста разговора, остающегося дословно. Применяется к ОБЪЁМУ (токены),
    /// а не к числу сообщений (QP-семантика): keepBudget = total * KeepRatio.
    /// Дефолт как в QP — 0.5.
    /// </summary>
    public double KeepRatio { get; set; } = 0.5;

    /// <summary>Минимум сообщений (без system) для попытки компакции.</summary>
    public int MinMessagesToCompact { get; set; } = 6;
}

/// <summary>Результат компакции: новый разговор + новые слои.</summary>
public sealed class CompactionResult
{
    public required List<ChatMessage> Conversation { get; init; }

    public required AgentLayers Layers { get; init; }
}

/// <summary>
/// Минимальная компакция L1/L2/L3 (DESIGN.md §16.5): бэкап — на вызывающем,
/// граница — по числу сообщений (серверных счётчиков нет), сводка — через LLM.
/// Промпты — константы; в Phase 2 переезжают в config/prompts.json
/// (паттерн PromptCatalog, §16.3 — опоздали, поправим).
/// </summary>
public sealed class ContextCompactor
{
    public const string SummarizeTemplate = """
        Ты — модуль слоя памяти работающего агента. Сожми рабочий сегмент в слой памяти.

        Структура (сохрани все секции, для пустых пиши (none)):
        ## Задача
        ## Решения
        ## Контекст
        ## Состояние (готово / в работе / заблокировано)
        ## Открытые нити
        ## Дальше
        ## Файлы

        Правила: короткие буллеты; сохраняй точные пути, команды, ошибки, числа, идентификаторы;
        не упоминай процесс сжатия; выведи только текст слоя.

        <сегмент>
        {{transcript}}
        </сегмент>
        """;

    public const string MergeTemplate = """
        Объедини два слоя памяти в один плотный. L1 — старее, L2 — новее.
        L1 и L2 будут выброшены после слияния: всё важное перенеси в результат.
        При конфликте побеждает L2. Сохрани структуру слоёв (секции ##).

        <l1>
        {{l1}}
        </l1>

        <l2>
        {{l2}}
        </l2>
        """;

    private static readonly Regex PlaceholderRegex = new(@"\{\{(\w+)\}\}", RegexOptions.Compiled);

    /// <summary>
    /// Оценка токенов: chars/4 для текста (серверных счётчиков в
    /// v1/chat/completions нет) + фиксированная оценка на каждое вложение-
    /// картинку (MULTIMODAL волна 4): реальный размер картинки в токенах
    /// неизвестен, поэтому на attachment начисляется <paramref name="imageTokenEstimate"/>
    /// (дефолт совпадает с MultimodalOptions.ImageTokenEstimate). Без этого
    /// компакция не срабатывала бы на «текст маленький, картинок много».
    /// </summary>
    /// <remarks>
    /// Считаем ТОЛЬКО то, что реально уходит в запрос (content + tool_calls +
    /// вложения). <c>Reasoning</c> НЕ учитываем: OpenAiLlmClient.BuildMessage
    /// его не включает — в контекст модели размышления не попадают, и их учёт
    /// завышал оценку (компакция триггерилась раньше срока).
    /// </remarks>
    public static int EstimateTokens(
        IReadOnlyList<ChatMessage> messages,
        int imageTokenEstimate = MultimodalOptions.DefaultImageTokenEstimate)
    {
        var chars = 0;
        var images = 0;
        foreach (var message in messages)
        {
            chars += message.Content?.Length ?? 0;
            foreach (var call in message.ToolCalls)
            {
                chars += call.Name.Length + call.ArgumentsJson.Length;
            }

            // Tool-вложения — UI-only копия (load_image), на wire не уходят.
            if (message.Role != ChatRole.Tool && message.Attachments is { Count: > 0 })
            {
                images += message.Attachments.Count;
            }
        }

        return chars / 4 + images * imageTokenEstimate;
    }

    /// <summary>
    /// Предрасчёт размера промпта после компакции: дословный хвост (от
    /// <see cref="FindBoundary"/>). Это НИЖНЯЯ оценка — сводка и инструменты не
    /// учитываются (они только увеличивают размер), поэтому оценка оптимистична:
    /// «не влезает» = заведомо не влезет (один хвост не влезает), «влезает» =
    /// скорее всего влезет. 0 — сжимать нечего (граница в конце), компакция не
    /// поможет. Грубая оценка (chars/4), не серверный счётчик — для решения
    /// кандидата, а не для записи истории.
    /// </summary>
    public static int EstimateCompactedPrompt(
        IReadOnlyList<ChatMessage> conversation, CompactionOptions options, int imageEstimate)
    {
        var boundary = FindBoundary(conversation.ToList(), options);
        if (boundary >= conversation.Count)
        {
            return 0;
        }
        return EstimateTokens(conversation.Skip(boundary).ToList(), imageEstimate);
    }

    /// <summary>
    /// Граница компакции: индекс первого сообщения, остающегося дословно.
    /// QP-семантика: keepRatio применяется к ОБЪЁМУ (сумма оценок токенов
    /// сообщений), а не к числу сообщений; хвост набирается с конца, пока не
    /// выбран keepBudget; хвост ограничен 70% окна модели, иначе следующая
    /// генерация не влезет. messageTokens — точные токены сообщений
    /// (MessageTokenWeights); null — оценка chars/4. D-13 (волна 4): НЕ
    /// предполагаем, что conversation[0] — system. Возвращает
    /// conversation.Count, если сжимать нечего.
    /// </summary>
    public static int FindBoundary(
        List<ChatMessage> conversation,
        CompactionOptions options,
        int windowSize = 0,
        int[]? messageTokens = null)
    {
        var head = HeadSize(conversation);
        var total = conversation.Count - head;
        if (total < options.MinMessagesToCompact)
        {
            return conversation.Count;
        }

        var estimates = new int[conversation.Count];
        var sum = 0;
        for (var i = 0; i < conversation.Count; i++)
        {
            estimates[i] = messageTokens is not null && i < messageTokens.Length
                ? messageTokens[i]
                : EstimateChars(conversation[i]) / 4;
            sum += estimates[i];
        }

        var keepBudget = (int)(sum * options.KeepRatio);
        if (windowSize > 0)
        {
            keepBudget = Math.Min(keepBudget, (int)(windowSize * 0.7));
        }

        var boundary = conversation.Count;
        var tail = 0;
        for (var i = conversation.Count - 1; i >= head; i--)
        {
            // Пост-проверка: сообщение, которое ВЫВЕДЁТ хвост за бюджет, не
            // включаем (иначе одна гигантская tool-выдача съест весь бюджет и
            // граница схлопнется в голову). Исключение — пустой хвост: одно
            // сообщение в хвосте лучше, чем ничего.
            if (tail > 0 && tail + estimates[i] > keepBudget)
            {
                break;
            }

            tail += estimates[i];
            boundary = i;
        }

        // Хвост не может НАЧИНАТЬСЯ с tool-сообщения (tool-результат без своего
        // вызова — шаблон отрендерит битый чат): сдвигаем границу назад, чтобы
        // цепочка assistant(tool_calls) → tool[ → tool...] ушла в хвост ЦЕЛИКОМ.
        while (boundary > head && boundary < conversation.Count && conversation[boundary].Role == ChatRole.Tool)
        {
            boundary--;
        }

        return boundary > head && boundary < conversation.Count ? boundary : conversation.Count;
    }

    /// <summary>
    /// Символов в сообщении (content + tool-вызовы + шаблонные маркеры ~8).
    /// Reasoning НЕ входит: в запрос модели он не уходит (см. EstimateTokens).
    /// </summary>
    public static int EstimateChars(ChatMessage message)
    {
        var chars = message.Content.Length;
        foreach (var call in message.ToolCalls)
        {
            chars += call.Name.Length + call.ArgumentsJson.Length;
        }

        return chars + 8;
    }

    /// <summary>
    /// Число ведущих сообщений, не сжимаемых компакцией: system, если он стоит
    /// на индексе 0 (инвариант AgentSupervisor: system — всегда первый).
    /// </summary>
    private static int HeadSize(List<ChatMessage> conversation) =>
        conversation.Count > 0 && conversation[0].Role == ChatRole.System ? 1 : 0;

    /// <summary>
    /// Текст для серверного счётчика (/tokenize): содержимое сообщений так,
    /// как оно уходит в запрос — content + tool_calls (reasoning в запрос НЕ
    /// входит и здесь не считается). Аппроксимация собранного промпта: шаблон
    /// чата и схемы инструментов сервер применяет сам; расхождение покрыто
    /// overflow-retry (400 → принудительная компакция).
    /// </summary>
    public static string BuildCountText(IReadOnlyList<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var message in messages)
        {
            if (!string.IsNullOrEmpty(message.Content))
            {
                sb.Append(message.Content).Append('\n');
            }

            foreach (var call in message.ToolCalls)
            {
                sb.Append(call.Name).Append(call.ArgumentsJson).Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>Транскрипт сегмента для суммаризации (роль + контент + tool-вызовы).</summary>
    public static string BuildTranscript(IReadOnlyList<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var message in messages)
        {
            sb.Append('[').Append(message.Role.ToString().ToLowerInvariant()).Append("] ");
            if (message.ToolCalls.Count > 0)
            {
                sb.Append("tool_calls: ");
                sb.Append(string.Join(", ",
                    message.ToolCalls.Select(call => $"{call.Name}({call.ArgumentsJson})")));
            }

            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                if (message.ToolCalls.Count > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(message.Content);
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Компакция: сводка префикса → ротация слоёв → новый разговор
    /// (system с блоком слоёв + хвост). Null — если сжимать нечего или сводка пуста.
    /// Полный режим («суммаризовать весь контекст», QP-паттерн): граница — конец
    /// разговора, вся история после system уходит в слои; MinMessagesToCompact
    /// не применяется — режим явный (кнопка UI).
    /// </summary>
    public async Task<CompactionResult?> CompactAsync(
        List<ChatMessage> conversation,
        AgentLayers layers,
        string systemPrompt,
        Func<string, CancellationToken, Task<string>> complete,
        CompactionOptions? options = null,
        bool full = false,
        int windowSize = 0,
        int[]? messageTokens = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new CompactionOptions();
        var head = HeadSize(conversation);
        int boundary;
        if (full)
        {
            // «Суммаризовать весь контекст»: вся история после system → слои,
            // в разговоре остаётся только system с блоком слоёв.
            boundary = conversation.Count;
            if (boundary <= head)
            {
                return null;
            }
        }
        else
        {
            boundary = FindBoundary(conversation, options, windowSize, messageTokens);
            if (boundary >= conversation.Count)
            {
                return null;
            }
        }

        var transcript = BuildTranscript(conversation.GetRange(head, boundary - head));
        var summary = await complete(
            Render(SummarizeTemplate, new Dictionary<string, string> { ["transcript"] = transcript }),
            cancellationToken);
        if (string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        // Ротация: новый L3 = сводка, старый L3 → L2, L1+L2 → слияние → новый L1 (§16.5).
        var newL1 = layers.L1;
        if (!string.IsNullOrWhiteSpace(layers.L1) || !string.IsNullOrWhiteSpace(layers.L2))
        {
            var merged = await complete(
                Render(MergeTemplate, new Dictionary<string, string>
                {
                    ["l1"] = layers.L1 ?? "(none)",
                    ["l2"] = layers.L2 ?? "(none)",
                }),
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(merged))
            {
                newL1 = merged;
            }
        }

        var newLayers = new AgentLayers { L1 = newL1, L2 = layers.L3, L3 = summary.Trim() };

        var systemMessage = conversation.Find(message => message.Role == ChatRole.System);
        var layersBlock = newLayers.ToPromptBlock();
        var newConversation = new List<ChatMessage>
        {
            new()
            {
                Id = systemMessage?.Id ?? 0,
                Role = ChatRole.System,
                Content = string.IsNullOrWhiteSpace(layersBlock)
                    ? systemPrompt
                    : systemPrompt + "\n\n" + layersBlock,
            },
        };
        for (var i = boundary; i < conversation.Count; i++)
        {
            newConversation.Add(conversation[i]);
        }

        return new CompactionResult
        {
            Conversation = newConversation,
            Layers = newLayers,
        };
    }

    /// <summary>Однопроходная замена плейсхолдеров (§16.3: последовательные Replace
    /// подставили бы плейсхолдер внутри уже подставленного значения).</summary>
    private static string Render(string template, IReadOnlyDictionary<string, string> args) =>
        PlaceholderRegex.Replace(template, match =>
            args.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
}