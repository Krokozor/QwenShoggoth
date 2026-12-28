using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Запрос агентного цикла. Конфигурация снапшотится на старте хода
/// (DESIGN.md §16.1): смена настроек действует со следующего хода.
/// </summary>
public sealed class AgentLoopRequest
{
    /// <summary>Разговор; цикл мутирует его (добавляет assistant- и tool-сообщения).</summary>
    public required List<ChatMessage> Conversation { get; init; }

    /// <summary>Справка рантайма на текущий ход. Не добавляется в историю или системную роль.</summary>
    public string? TurnContext { get; init; }

    /// <summary>
    /// Системный промпт, собранный на ход (SHELF_PROMPT: база профиля/оверрайда
    /// + индекс полок). Если задан, цикл заменяет ведущие system-сообщения
    /// разговора этим текстом в копии запроса — персистентную историю не
    /// мутирует. Null — старое поведение: разговор уходит как есть.
    /// </summary>
    public string? SystemPrompt { get; init; }

    /// <summary>
    /// Gate мутаций разговора (волна 2, P1-3): UI-читатели берут снимок под тем
    /// же локом. Null — мутации без лока (тесты/прямой запуск цикла).
    /// </summary>
    public object? ConversationGate { get; init; }

    /// <summary>Счётчик id сообщений (монотонный, id не переиспользуются — §16.16).</summary>
    public MessageIdState MessageIds { get; init; } = new();

    /// <summary>LLM-клиент (уже разрешён через SlotManager).</summary>
    public required ILlmClient Llm { get; init; }

    internal Action? OnEmptyRetry { get; set; }
    internal Action<long>? OnToolMeasured { get; set; }

    /// <summary>
    /// Имя модели с выбранного endpoint'а (D-10, волна 4). Null — серверная
    /// дефолтная модель. Set (не init): горячая смена сервера посредине хода
    /// (MigratingTurnClient) обновляет подпись на модель НОВОГО endpoint'а.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Endpoint (id из servers.json), разрешённый для хода (ResolveLlm).
    /// Цепляется к assistant-сообщениям (CHAT_STYLE_EDGES волна 2):
    /// пер-сообщенческая подпись «модель@слот» в UI. Null — прямой запуск
    /// цикла (тесты). Set (не init): горячая смена сервера посредине хода
    /// (MigratingTurnClient) обновляет подпись на новый endpoint.
    /// </summary>
    public string? ServerId { get; set; }

    /// <summary>
    /// Разрешены ли картинки этому ходу (MULTIMODAL волна 1): выставляется из
    /// ServerEndpoint.Vision при ResolveLlm. Прокидывается в LlmRequest.
    /// AllowImages; false — вложения деградируют в заглушку. Дефолт false
    /// (прямой запуск цикла в тестах картинок не шлёт). Set (не init):
    /// горячая смена сервера обновляет зрение нового endpoint'а.
    /// </summary>
    public bool AllowImages { get; set; }

    /// <summary>Тулзы, рекламируемые модели (реестр + терминальные).</summary>
    public IReadOnlyList<ToolDefinition> Tools { get; init; } = [];

    /// <summary>Исполнитель тулз для не-терминальных вызовов.</summary>
    public IToolRegistry? ToolRegistry { get; init; }

    /// <summary>
    /// Профиль агента — политика тулз применяется ПРИ ИСПОЛНЕНИИ (волна 2/v2 H-1):
    /// DeniedTools/AllowedTools проверяются до ExecuteAsync, а не только при
    /// рекламировании тулз в промпте. Иначе галлюцинация модели или prompt-инъекция
    /// исполняет запрещённый тул. Null — проверки нет (прямой запуск цикла в тестах).
    /// </summary>
    public AgentProfile? Profile { get; init; }

    /// <summary>
    /// Активные полки этого хода (TOOL_SHELVES): снапшот на старте хода; мутации
    /// в середине хода (activate_shelf/деактивация из UI) подхватываются через
    /// <see cref="RefreshPrompt"/> — активация действует НЕМЕДЛЕННО (TOOL_SHELVES
    /// §3.6 «активация немедленная»), не дожидаясь следующего хода. Гейт
    /// сгруппированных тулз при исполнении: тулза, чья полка не в списке, не
    /// исполняется, даже если зарегистрирована (инвариант «рекламируется =
    /// разрешено», DESIGN.md §16.6). Пусто — все полки неактивны (сгруппированные
    /// тулзы закрыты; у существующих тулз групп нет — поведение не меняется).
    /// </summary>
    public IReadOnlyCollection<string> ActiveShelves { get; init; } = [];

    /// <summary>
    /// Mid-turn refresh промпта (TOOL_SHELVES): цикл зовёт его на границе итераций,
    /// передавая снапшот полок, который сейчас использует. Если колбэк вернул
    /// непустой результат (полки изменились — activate_shelf/deactivate_shelf/UI),
    /// цикл подменяет тулзы/каталог/системный промпт и снапшот полок для
    /// последующих итераций: активация полки действует сразу, модель продолжает
    /// работу в том же ходе. Null — части фиксированы на ход (тесты/прямой запуск
    /// цикла; прежнее поведение).
    /// </summary>
    public Func<IReadOnlyCollection<string>, AgentLoopPromptRefresh?>? RefreshPrompt { get; init; }

    /// <summary>Контекст исполнения тулз (агент, рабочая директория, задача).</summary>
    public required ToolContext Context { get; init; }

    /// <summary>
    /// Автокаппинг вывода тулз (DESIGN.md §18): вывод крупнее порога сохраняется
    /// в attachment (Context.SaveAttachment), в разговор идёт превью + тег.
    /// Null — каппинг выключен (тесты/прямой запуск цикла).
    /// </summary>
    public AutoCapLimits? ToolOutputCaps { get; init; }

    /// <summary>
    /// Roslyn-диагностика (ROSLYN.md волна 1): снапшот на старте хода (как
    /// ToolOutputCaps — смена настроек действует со следующего хода). Null или
    /// Enabled=false — батчевая диагностика .cs-правок пропускается.
    /// </summary>
    public RoslynOptions? Roslyn { get; init; }

    /// <summary>
    /// Домашний RoslynService для диагностики (ROSLYN.md). Null — берётся
    /// <see cref="RoslynService.Shared"/> (пиндант из Program.cs). Задаётся в
    /// тестах, чтобы не зависеть от статического дома.
    /// </summary>
    public RoslynService? RoslynHome { get; init; }

    /// <summary>
    /// Цель Roslyn-диагностики (ROSLYN.md волна 4): per-agent трек C#-проекта
    /// (csharp.json в папке данных агента) либо домашний солюшен. AgentLoop
    /// резолвит её на батч .cs-правок через <c>Resolve(context)</c>: есть трек —
    /// диагностика по трекаемому проекту, нет трека + home — домашний солюшен,
    /// нет трека + внешний WorkDir — честная ошибка (диагностика пропускается).
    /// Null — прежнее поведение (только домашний солюшен).
    /// </summary>
    public Shoggoth.Core.Tools.Roslyn.RoslynToolTarget? RoslynTarget { get; init; }

    /// <summary>
    /// Лимит итераций цикла за ход. Единственный источник — глобальная настройка
    /// (HostRuntimeOptions.MaxTurns, config/settings.json). -1 — без лимита
    /// (глобальная настройка отвечает за то, чем зацикливание ловят вместо
    /// потолка).
    /// </summary>
    public int MaxIterations { get; init; } = 50;

    /// <summary>
    /// Лимит tool-вызовов за ход. -1 — без лимита (см. <see cref="MaxIterations"/>).
    /// </summary>
    public int MaxToolCalls { get; init; } = 50;

    /// <summary>
    /// Лимит рероллов пустого ответа модели (DIRECTOR_PROTOCOL, волна 4): модель
    /// не дала ни текста, ни тулзов — пустое assistant-сообщение в разговор НЕ
    /// добавляется (засорение контекста, поломка well-formedness), запрос
    /// рероллится. По исчерпании лимита — ошибка (иначе сломанная модель зациклит
    /// ход). -1 — рероллы без лимита.
    /// </summary>
    public int MaxEmptyRerolls { get; init; } = 2;

    public double? Temperature { get; init; }

    public int MaxTokens { get; init; } = 4096;

    // ── Семплер и thinking (профиль → цикл → LlmRequest; null = дефолт сервера) ──

    public double? TopP { get; init; }

    public int? TopK { get; init; }

    public double? PresencePenalty { get; init; }

    public double? FrequencyPenalty { get; init; }

    public double? RepetitionPenalty { get; init; }

    public double? MinP { get; init; }

    public int? Seed { get; init; }

    public string? ReasoningEffort { get; init; }

    public bool? EnableThinking { get; init; }

    public bool? PreserveThinking { get; init; }

    // ── Волна 3: диагностика промпта и mid-turn очередь (паттерны QP) ──

    /// <summary>
    /// Сохранять снапшот промпта в assistant-сообщение (HostRuntimeOptions.SavePrompts;
    /// QP-паттерн SaveGenerationPrompts — дефолт ВЫКЛ: промпт жжёт память,
    /// копия растущего чата на каждую итерацию).
    /// </summary>
    public bool SavePrompts { get; init; }

    /// <summary>
    /// Mid-turn инъекция (QP-паттерн QueuedMessageProvider, «отправить при
    /// следующей возможности»): цикл зовёт её на границе итераций — после
    /// тулзов предыдущей, ПЕРЕД следующим вызовом модели. Провайдер сам сливает
    /// отложенные inbox-сообщения в разговор (под гейтами сессии); цикл их не
    /// добавляет повторно. На первой итерации не зовётся: ход только начался,
    /// inbox уже слит на входе хода (DrainInbox). Null — инъекции нет (прямой
    /// запуск цикла в тестах).
    /// </summary>
    public Action? QueuedMessageProvider { get; init; }

    /// <summary>
    /// Пер-итерационный хук защиты от лупов (LOOP_GUARD.md §3-§4): цикл зовёт его
    /// на границе итераций (после тулзов и flush батча, ПЕРЕД следующим вызовом
    /// модели), передавая tool-вызовы и результаты ЭТОЙ итерации. Супервайзер
    /// использует его для: append истории (крах-устойчивость), скоринга детектора
    /// лупов и проверки бюджет-гарда компакции. Null — хука нет (прямой запуск
    /// цикла в тестах).
    /// </summary>
    internal Func<LoopIterationSnapshot, CancellationToken, Task>? OnIterationEnd { get; set; }

    // ── TOOL_VISIBILITY волна 3: живая консоль тулз ──

    /// <summary>
    /// Живой вывод тулз (callId, chunk): супервайзер провязывает в поток
    /// событий (ToolOutputEvent). AgentLoop привязывает
    /// Context.ReportOutput на каждом вызове с callId этого вызова.
    /// Null — стрим не привязан (тесты/прямой запуск цикла).
    /// </summary>
    public Action<string, string>? ToolOutputSink { get; init; }
}

/// <summary>Мутабельный счётчик id сообщений (общий между сессией и циклом).</summary>
public sealed class MessageIdState
{
    public int Next { get; set; } = 1;
}

/// <summary>
/// Новые части промпта после mid-turn изменения (TOOL_SHELVES): цикл
/// <see cref="AgentLoop"/> подменяет ими тулзы/каталог/системный промпт и
/// снапшот активных полок для последующих итераций хода.
/// </summary>
/// <param name="Tools">Тулзы, рекламируемые модели после изменения.</param>
/// <param name="GatewayCatalog">Каталог gateway (директор/spawn) либо null.</param>
/// <param name="SystemPrompt">Собранный системный промпт (индекс полок обновлён) либо null.</param>
/// <param name="ActiveShelves">Активные полки после изменения (гейт исполнения).</param>
public sealed record AgentLoopPromptRefresh(
    IReadOnlyList<ToolDefinition> Tools,
    string? GatewayCatalog,
    string? SystemPrompt,
    IReadOnlyCollection<string> ActiveShelves);

/// <summary>
/// Снимок одной итерации цикла для пер-итерационного хука (LOOP_GUARD.md §3):
/// tool-вызовы assistant-сообщения и результаты их исполнения. Хеш вызова/результата
/// для детектора лупов строит вызывающий (супервайзер), цикл передаёт сырые данные.
/// </summary>
/// <param name="Calls">Tool-вызовы этой итерации (имя+аргументы).</param>
/// <param name="Outcomes">Результаты исполнения (имя+текст), в порядке батча.</param>
public sealed record LoopIterationSnapshot(
    IReadOnlyList<ToolCall> Calls,
    IReadOnlyList<ToolOutcome> Outcomes,
    ChatMessage? Assistant = null);

/// <summary>Результат одного tool-вызова итерации (имя + текст вывода).</summary>
/// <param name="Name">Имя тулзы.</param>
/// <param name="Result">Текст вывода (СЫРОЙ, до автокаппинга: FlushBatch не
/// возвращает каппнутый вариант обратно в BatchResult — для детектора лупов
/// сырой точнее: у каппованных превью разных больших выводов с общим префиксом
/// мог бы быть ложный «повтор»).</param>
public sealed record ToolOutcome(string Name, string Result);
