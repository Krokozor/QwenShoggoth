using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Волна 4 — политика ошибок (DIRECTOR_PROTOCOL): ретрай ошибки сервера (5xx)
/// с бэкоффом и бюджетом, флаг паузы <see cref="AgentSession.WaitingForSlot"/>.
/// Реролл пустого ответа модели — в AgentLoopTests (уровень цикла).
/// </summary>
public class Wave4ErrorPolicyTests : IDisposable
{
    // Временные каталоги сторов и журналы — чистятся в Dispose (конвенция
    // тест-классов: SpawnHierarchyTests и др.), иначе после каждого прогона
    // в %TEMP% копятся shoggoth_w4_* каталоги.
    private readonly List<string> _roots = [];
    private readonly List<IDisposable> _disposables = [];

    [Fact]
    public async Task ServerError500_Retries_ThenSucceeds()
    {
        // 5xx — пауза (WaitingForSlot), бэкофф, повтор: на 2-м запросе модель
        // отвечает текстом — ход завершился штатно.
        var llm = new FlakyLlmClient(
            failuresBeforeSuccess: 1, new LlmHttpStatusException(500, "server error"));
        var supervisor = CreateSupervisor(llm);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal("ок", outcome.FinalText);
        Assert.Equal(2, llm.Attempts); // 1-й — 5xx, 2-й — успех
        // Пауза снята после хода (флаг не протёк).
        Assert.False(supervisor.GetSession(id).WaitingForSlot);
    }

    [Fact]
    public async Task ServerError500_ExhaustsBudget_ThenError()
    {
        // 5xx persists — после MaxServerRetries (3) ретраев ход завершается
        // ошибкой (сломанный сервер не зациклит ход бесконечно).
        var llm = new FlakyLlmClient(
            failuresBeforeSuccess: 10, new LlmHttpStatusException(500, "server error"));
        var supervisor = CreateSupervisor(llm);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(4, llm.Attempts); // первичный + 3 ретрая
        Assert.False(supervisor.GetSession(id).WaitingForSlot);
    }

    [Fact]
    public async Task ClientError400_NotRetried()
    {
        // 4xx (кроме 408/429) — вина клиента, повтор бессмысленен: ошибка
        // сразу, один запрос (ретрай только на серверные).
        var llm = new FlakyLlmClient(
            failuresBeforeSuccess: 10, new LlmHttpStatusException(400, "bad request"));
        var supervisor = CreateSupervisor(llm);
        var id = supervisor.Spawn("worker", "Воркер");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Equal(1, llm.Attempts); // без ретрая
    }

    private AgentSupervisor CreateSupervisor(ILlmClient llm)
    {
        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_w4_" + Guid.NewGuid().ToString("N")[..8]);
        _roots.Add(root);
        var store = new JsonFileStore(root);
        var events = new FileEventLog(store);
        _disposables.Add(events);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => llm);
        var supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots);
        supervisor.RegisterProfile(new AgentProfile { Id = "worker", Name = "Worker" });
        return supervisor;
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); }
            catch { /* best effort */ }
        }

        foreach (var root in _roots)
        {
            try { Directory.Delete(root, true); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Клиент, бросающий <paramref name="failure"/> на первых
    /// <paramref name="failuresBeforeSuccess"/> вызовах, дальше — текст «ок».
    /// </summary>
    private sealed class FlakyLlmClient : ILlmClient
    {
        private readonly Exception _failure;
        private readonly int _failuresBeforeSuccess;

        public int Attempts { get; private set; }

        public FlakyLlmClient(int failuresBeforeSuccess, Exception failure)
        {
            _failuresBeforeSuccess = failuresBeforeSuccess;
            _failure = failure;
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Attempts <= _failuresBeforeSuccess)
            {
                throw _failure;
            }

            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "ок" };
            yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
        }
    }
}