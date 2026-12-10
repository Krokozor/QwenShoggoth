using System.Text;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Координатор компакции контекста (DESIGN §16.5) — вынесен из AgentSupervisor
/// (аудит, разрез бог-класса): порог/принудительная/ручная компакция, слоистый
/// конвейер L1/L2/L3, живое превью стрима и сервисная суммаризация.
///
/// Границы с супервайзером: сессию ищет через <c>findSession</c>, LLM для
/// суммаризации резолвит через <c>resolveLlm</c> (тот же резолв, что и у хода —
/// слот/фолбэк/подпись), оповещение UI — колбэком <c>onCompactionChanged</c>
/// (безопасный raise события CompactionChanged супервайзера). Мутации разговора —
/// под <c>ConversationGate</c> сессии; ручной компакции занимает слот хода
/// (TryBeginTurn), чтобы цикл не мутировал разговор по снимку.
/// </summary>
public sealed class AgentCompactionCoordinator
{
    private readonly IAgentStore? _store;
    private readonly CompactionOptions? _compaction;
    private readonly MultimodalOptions? _multimodal;
    private readonly IEventLog _events;
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly Func<AgentSession, (ILlmClient Client, string? Model, string ServerId, bool Vision)> _resolveLlm;
    private readonly Action<AgentId> _onCompactionChanged;
    private readonly ContextCompactor _compactor = new();

    public AgentCompactionCoordinator(
        IAgentStore? store,
        CompactionOptions? compaction,
        MultimodalOptions? multimodal,
        IEventLog events,
        Func<AgentId, AgentSession?> findSession,
        Func<AgentSession, (ILlmClient Client, string? Model, string ServerId, bool Vision)> resolveLlm,
        Action<AgentId> onCompactionChanged)
    {
        _store = store;
        _compaction = compaction;
        _multimodal = multimodal;
        _events = events;
        _findSession = findSession;
        _resolveLlm = resolveLlm;
        _onCompactionChanged = onCompactionChanged;
    }

    /// <summary>
    /// Минимальная компакция L1/L2/L3 (§16.5): бэкап → слоистый конвейер →
    /// перезапись разговора. Ошибки наружу не бросаются — компакция не ломает ход.
    /// </summary>
    public async Task MaybeCompactAsync(AgentSession session, CancellationToken cancellationToken)
    {
        if (_store is null || _compaction is null)
        {
            return;
        }

        var snapshot = session.ConversationSnapshot();
        // MULTIMODAL (волна 4): картинки учитываются в оценке токенов (иначе
        // «текст маленький, картинок много» никогда не триггерит компакцию).
        var imageTokens = _multimodal?.ImageTokenEstimate ?? 1024;
        if (ContextCompactor.EstimateTokens(snapshot, imageTokens) < _compaction.MaxEstimatedTokens)
        {
            return;
        }

        await CompactCoreAsync(session, cancellationToken);
    }

    /// <summary>
    /// Принудительная компакция для overflow-retry (DESIGN §16.1, волна 2, P2-5):
    /// сервер отказал с «context exceeded» — сжимаем разговор и повторяем ход.
    /// </summary>
    public Task<CompactionOutcome> ForceCompactAsync(AgentSession session, CancellationToken cancellationToken) =>
        _store is null || _compaction is null
            ? Task.FromResult(CompactionOutcome.NotConfigured)
            : CompactCoreAsync(session, cancellationToken);

    /// <summary>
    /// Ручная компакция из UI («Сжать контекст»). Занимает слот хода
    /// (TryBeginTurn): пока идёт компакция, RunTurnAsync вернёт Busy — цикл
    /// не мутирует разговор, пока сводка строится по снимку. Автоматическая
    /// компакция после хода (MaybeCompactAsync) от этого не зависит: она
    /// вызывается изнутри хода, когда слот уже занят этим же ходом.
    /// </summary>
    public Task<(bool Ok, string Message)> CompactNowAsync(AgentId agentId) =>
        CompactManualAsync(agentId, full: false);

    /// <summary>
    /// Ручная «суммаризовать весь контекст» из UI (QP-паттерн): тот же слоистый
    /// конвейер, но граница — конец разговора: вся история после system уходит
    /// в слои, в чате остаётся только system-промпт с блоком слоёв.
    /// MinMessagesToCompact не применяется — режим явный.
    /// </summary>
    public Task<(bool Ok, string Message)> CompactAllNowAsync(AgentId agentId) =>
        CompactManualAsync(agentId, full: true);

    private async Task<(bool Ok, string Message)> CompactManualAsync(AgentId agentId, bool full)
    {
        if (_store is null || _compaction is null)
        {
            return (false, "Компакция не настроена");
        }

        var session = _findSession(agentId);
        if (session is null)
        {
            return (false, "Агент не найден");
        }

        if (!session.TryBeginTurn())
        {
            return (false, "Агент занят: компакция возможна в простое (иначе — автоматически после хода)");
        }

        try
        {
            var outcome = await CompactCoreAsync(session, CancellationToken.None, full);
            return outcome switch
            {
                CompactionOutcome.Compacted => (true, full
                    ? "Весь контекст суммаризован: сводка сохранена в слои памяти"
                    : "Разговор сжат: сводка сохранена в слои памяти"),
                CompactionOutcome.NothingToCompact => (false, full
                    ? "Сжимать нечего: в разговоре нет сообщений после system"
                    : "Сжимать нечего: разговор короче порога"),
                CompactionOutcome.Failed => (false, "Компакция не удалась: история цела, см. журнал"),
                _ => (false, "Компакция не настроена"),
            };
        }
        finally
        {
            session.EndTurn();
        }
    }

    private async Task<CompactionOutcome> CompactCoreAsync(
        AgentSession session,
        CancellationToken cancellationToken,
        bool full = false)
    {
        if (_store is null || _compaction is null)
        {
            return CompactionOutcome.NotConfigured;
        }

        var agentId = session.Agent.Id.Value;
        session.SetCompacting(true);
        session.CompactionStage = full ? "Суммаризация всего контекста" : "Суммаризация";
        session.CompactionPreview = "";
        _onCompactionChanged(session.Agent.Id);

        // Превью стрима (паттерн QP CompactionPreview): сводка сегмента печатается
        // в UI по мере генерации; троттлинг ~100 мс, чтобы не топить circuit.
        var lastRaise = DateTime.MinValue;
        void OnSummaryDelta(string? delta)
        {
            session.CompactionPreview = (session.CompactionPreview ?? "") + delta;
            var now = DateTime.UtcNow;
            if (now - lastRaise < TimeSpan.FromMilliseconds(100))
            {
                return;
            }

            lastRaise = now;
            _onCompactionChanged(session.Agent.Id);
        }

        // Конвейер делает до двух LLM-вызовов: сводка сегмента, затем слияние
        // старых слоёв. Превью стримим только сводку — слияние короткое и
        // служебное; для него достаточно стадии.
        var summarizeCall = 0;
        try
        {
            var layers = _store.LoadLayers(agentId) ?? new AgentLayers();
            var result = await _compactor.CompactAsync(
                session.ConversationSnapshot().ToList(),
                layers,
                session.Profile.SystemPrompt,
                (prompt, ct) =>
                {
                    summarizeCall++;
                    if (summarizeCall == 1)
                    {
                        return SummarizeAsync(session, prompt, ct, OnSummaryDelta);
                    }

                    session.CompactionStage = "Объединение слоёв";
                    session.CompactionPreview = null;
                    _onCompactionChanged(session.Agent.Id);
                    return SummarizeAsync(session, prompt, ct);
                },
                _compaction,
                full,
                cancellationToken);
            if (result is null)
            {
                return CompactionOutcome.NothingToCompact;
            }

            // Без бэкапа не сжимаем (§16.5).
            _store.BackupHistory(agentId);
            _store.SaveLayers(agentId, result.Layers);

            // In-place замена разговора (ссылки на список остаются валидными) —
            // под ConversationGate: читатели берут снимки (волна 2, P1-3).
            lock (session.ConversationGate)
            {
                session.Conversation.Clear();
                foreach (var message in result.Conversation)
                {
                    session.Conversation.Add(message);
                }
            }

            _store.SaveHistory(agentId, session.ConversationSnapshot());

            // Разговор заменён целиком, файл выровнен полным SaveHistory —
            // счётчик append-only персиста синхронизирован с новой длиной.
            session.HistoryPersistedCount = session.Conversation.Count;
            session.LastCompactedAt = DateTimeOffset.UtcNow;
            session.CompactionCount++;
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.ContextCompacted,
                PayloadJson = JsonSerializer.Serialize(new { agent = agentId }, DomainJson.Options),
                Actor = Actors.System,
            });
            return CompactionOutcome.Compacted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Ошибка компакции — не ломаем ход (бэкап/история целы, §16.5).
            return CompactionOutcome.Failed;
        }
        finally
        {
            session.SetCompacting(false);
            session.CompactionStage = null;
            session.CompactionPreview = null;
            _onCompactionChanged(session.Agent.Id);
        }
    }

    /// <summary>
    /// Одиночный LLM-вызов для сервисных нужд (суммаризация компакции).
    /// <paramref name="onDelta"/> — стриминг текста наружу (живое превью UI);
    /// вызывается на каждый контент-чанк, исключения глотать не нужно.
    /// </summary>
    private async Task<string> SummarizeAsync(
        AgentSession session,
        string prompt,
        CancellationToken cancellationToken,
        Action<string?>? onDelta = null)
    {
        // Служебный вызов (суммаризация компакции): id слота не нужен —
        // сообщение не пришивается к истории агента. Vision не нужен — промпт
        // суммаризации текстовый (вложений нет).
        var (client, model, _, _) = _resolveLlm(session);
        var request = new LlmRequest
        {
            Messages = [new ChatMessage { Role = ChatRole.User, Content = prompt }],
            Model = model,
            Temperature = session.Profile.Limits.Temperature,
            MaxTokens = 2048,
        };

        var text = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(request, cancellationToken))
        {
            if (chunk.Kind == LlmChunkKind.ContentDelta)
            {
                text.Append(chunk.Text);
                onDelta?.Invoke(chunk.Text);
            }
        }

        return text.ToString();
    }
}
