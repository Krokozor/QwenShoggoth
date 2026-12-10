using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;

namespace Shoggoth.Core.Slots;

/// <summary>
/// Менеджер слотов (DESIGN.md §5.2): выбор endpoint'а по пиннингу/приоритету/
/// доступности, пассивное здоровье (успех/отказ), fallback при упавшем пиннутом
/// сервере. Слоты перемещаются между агентами — модель аренды, не жёсткой привязки.
/// Возвращаемый клиент репортит здоровье обратно в менеджер.
/// </summary>
public sealed class SlotManager
{
    private readonly List<ServerEndpoint> _endpoints;
    private readonly Dictionary<string, EndpointHealth> _health;
    private readonly Dictionary<string, PriorityGate> _gates;
    private readonly Func<string, ILlmClient> _clientFactory;
    private readonly object _gate = new();

    /// <summary>Cooldown, по истечении Down endpoint'а пробуют снова (half-open).</summary>
    public TimeSpan DownCooldown { get; }

    /// <summary>Число подряд отказов до перевода endpoint'а в Down.</summary>
    public int FailureThreshold { get; }

    /// <summary>
    /// Сколько считается «активной» half-open пробой: пока проба не завершилась
    /// (успех/отказ), другие запросы Down endpoint не получают.
    /// </summary>
    public TimeSpan ProbeTimeout { get; }

    /// <summary>
    /// Таймаут ожидания свободного слота (волна 2, P2-6): без него насыщенный
    /// endpoint вешает ходы навсегда (директор стоит в очереди за собственным
    /// же зависшим стримом).
    /// </summary>
    public TimeSpan SlotWaitTimeout { get; }

    public SlotManager(
        IEnumerable<ServerEndpoint> endpoints,
        Func<string, ILlmClient> clientFactory,
        TimeSpan? downCooldown = null,
        int failureThreshold = 3,
        TimeSpan? probeTimeout = null,
        TimeSpan? slotWaitTimeout = null)
    {
        _endpoints = endpoints.ToList();
        _clientFactory = clientFactory;
        _health = _endpoints.ToDictionary(endpoint => endpoint.Id, _ => new EndpointHealth());
        _gates = _endpoints.ToDictionary(
            endpoint => endpoint.Id,
            endpoint => new PriorityGate(endpoint.MaxParallel));
        DownCooldown = downCooldown ?? TimeSpan.FromSeconds(30);
        FailureThreshold = Math.Max(1, failureThreshold);
        ProbeTimeout = probeTimeout ?? TimeSpan.FromSeconds(30);
        SlotWaitTimeout = slotWaitTimeout ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>Все endpoint'ы (для UI/дашборда).</summary>
    public IReadOnlyList<ServerEndpoint> Endpoints => _endpoints;

    /// <summary>Добавить endpoint (горячее обновление конфига, DESIGN.md §5.3).</summary>
    public void AddEndpoint(ServerEndpoint endpoint)
    {
        lock (_gate)
        {
            if (_endpoints.Any(e => e.Id == endpoint.Id))
            {
                throw new InvalidOperationException($"Endpoint '{endpoint.Id}' уже существует");
            }

            _endpoints.Add(endpoint);
            _health[endpoint.Id] = new EndpointHealth();
            _gates[endpoint.Id] = new PriorityGate(endpoint.MaxParallel);
        }
    }

    /// <summary>Удалить endpoint (вместе с здоровьем и шлюзом слотов).</summary>
    public bool RemoveEndpoint(string id)
    {
        lock (_gate)
        {
            var removed = _endpoints.RemoveAll(e => e.Id == id) > 0;
            _health.Remove(id);
            _gates.Remove(id);
            return removed;
        }
    }

    /// <summary>Обновить параметры endpoint'а (объект заменяется, здоровье и слоты сохраняются).</summary>
    public bool UpdateEndpoint(
        string id,
        string baseUrl,
        string model,
        int maxParallel,
        int priority,
        int contextLimit = 0,
        int outputLimit = 0)
    {
        lock (_gate)
        {
            var index = _endpoints.FindIndex(e => e.Id == id);
            if (index < 0)
            {
                return false;
            }

            _endpoints[index] = new ServerEndpoint
            {
                Id = id,
                BaseUrl = baseUrl,
                Model = model,
                MaxParallel = maxParallel,
                Priority = priority,
                ContextLimit = contextLimit,
                OutputLimit = outputLimit,
            };

            if (_gates.TryGetValue(id, out var gate))
            {
                gate.Capacity = Math.Max(1, maxParallel);
            }

            return true;
        }
    }

    /// <summary>
    /// Выбрать endpoint: пиннутый (если доступен) либо лучший по приоритету.
    /// Пиннутый упал — fallback на доступный (аренда слотов, §5.2).
    /// </summary>
    public ServerEndpoint ResolveEndpoint(string? pinnedServerId)
    {
        lock (_gate)
        {
            if (pinnedServerId is not null)
            {
                var pinned = _endpoints.Find(endpoint => endpoint.Id == pinnedServerId);
                if (pinned is not null && IsAvailable(pinned))
                {
                    return pinned;
                }
            }

            return _endpoints
                .Where(IsAvailable)
                .OrderByDescending(endpoint => endpoint.Priority)
                .ThenBy(endpoint => endpoint.Id, StringComparer.Ordinal)
                .FirstOrDefault()
                ?? throw new InvalidOperationException(
                    "Нет доступных LLM endpoint'ов (все Down или список пуст)");
        }
    }

    /// <summary>Клиент для агента: выбранный endpoint + аренда слота + репортинг здоровья.</summary>
    public ILlmClient Resolve(string? pinnedServerId) => Resolve(pinnedServerId, slotPriority: 0);

    /// <summary>
    /// Клиент для агента с приоритетом на серверные слоты (DESIGN.md §5.2):
    /// при нехватке слотов endpoint'а очереди обслуживаются по убыванию приоритета.
    /// </summary>
    public ILlmClient Resolve(string? pinnedServerId, int slotPriority) =>
        Wrap(ResolveEndpoint(pinnedServerId), slotPriority);

    /// <summary>Шлюз слотов endpoint'а (для тестов и дашборда: Active/WaitCount).</summary>
    public PriorityGate? GetGate(string serverId)
    {
        lock (_gate)
        {
            return _gates.TryGetValue(serverId, out var gate) ? gate : null;
        }
    }

    public void ReportSuccess(string serverId)
    {
        lock (_gate)
        {
            if (_health.TryGetValue(serverId, out var health))
            {
                health.State = EndpointState.Up;
                health.ConsecutiveFailures = 0;
                health.LastSuccessAt = DateTimeOffset.UtcNow;
                health.ProbeAt = null; // проба завершилась успехом
            }
        }
    }

    public void ReportFailure(string serverId)
    {
        lock (_gate)
        {
            if (_health.TryGetValue(serverId, out var health))
            {
                health.ConsecutiveFailures++;
                health.LastFailureAt = DateTimeOffset.UtcNow;
                health.ProbeAt = null; // проба завершилась отказом; cooldown пошёл заново
                if (health.ConsecutiveFailures >= FailureThreshold)
                {
                    health.State = EndpointState.Down;
                }
            }
        }
    }

    public EndpointState GetState(string serverId)
    {
        lock (_gate)
        {
            return _health.TryGetValue(serverId, out var health)
                ? health.State
                : EndpointState.Up;
        }
    }

    private bool IsAvailable(ServerEndpoint endpoint)
    {
        var health = _health[endpoint.Id];
        if (health.State == EndpointState.Up)
        {
            return true;
        }

        if (health.LastFailureAt is not { } lastFailure)
        {
            return true;
        }

        // Half-open: после cooldown endpoint'а дают пробу снова — но ОДНУ за раз.
        // Иначе волна запросов после cooldown одновременно навалится на, возможно,
        // всё ещё мёртвый сервер и сразу положит его заново.
        if (DateTimeOffset.UtcNow - lastFailure < DownCooldown)
        {
            return false;
        }

        if (health.ProbeAt is { } probe && DateTimeOffset.UtcNow - probe < ProbeTimeout)
        {
            return false;
        }

        health.ProbeAt = DateTimeOffset.UtcNow;
        return true;
    }

    private ILlmClient Wrap(ServerEndpoint endpoint, int slotPriority)
    {
        // Гейт читаем под тем же локом, что и мутации endpoint'ов: иначе
        // конкурентный RemoveEndpoint даст KeyNotFoundException.
        lock (_gate)
        {
            if (!_gates.TryGetValue(endpoint.Id, out var gate))
            {
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.Id}' удалён между выбором и арендой слота");
            }

            return new SlotLeaseLlmClient(
                _clientFactory(endpoint.BaseUrl),
                endpoint.Id,
                gate,
                slotPriority,
                this);
        }
    }

    /// <summary>
    /// Обёртка клиента: аренда слота endpoint'а (приоритетная очередь) на время
    /// стрима + репортинг здоровья. Аренда берётся до первого чанка и отпускается
    /// после последнего; отмена в очереди аренды не потребляет (нейтральна для
    /// здоровья). 4xx (кроме 408/429) — вина клиента, не сервера: нейтрально
    /// для здоровья endpoint'а (волна 2, P2-4).
    /// </summary>
    private sealed class SlotLeaseLlmClient : ILlmClient
    {
        private readonly ILlmClient _inner;
        private readonly string _serverId;
        private readonly PriorityGate _gate;
        private readonly int _slotPriority;
        private readonly SlotManager _manager;

        public SlotLeaseLlmClient(
            ILlmClient inner,
            string serverId,
            PriorityGate gate,
            int slotPriority,
            SlotManager manager)
        {
            _inner = inner;
            _serverId = serverId;
            _gate = gate;
            _slotPriority = slotPriority;
            _manager = manager;
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Ждём серверный слот (приоритетная очередь, DESIGN.md §5.2).
            // До получения аренды — стрима нет, репортинга здоровья нет.
            await AcquireSlotAsync(cancellationToken);

            // yield в try с catch запрещён (CS1626) — ведём enumerator вручную:
            // перехватываем ошибку стрима для классификации здоровья, успех
            // репортим после полного стрима, отмену (токен) считаем нейтральной.
            // Создание enumerator'а — ТОЖЕ в try: клиент может бросить
            // синхронно на вызове StreamAsync (тогда finally обязан отработать).
            var completed = false;
            Exception? streamError = null;
            IAsyncEnumerator<LlmChunk>? enumerator = null;
            try
            {
                enumerator = _inner
                    .StreamAsync(request, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);

                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync();
                    }
                    catch (Exception ex)
                    {
                        streamError = ex;
                        throw;
                    }

                    if (!moved)
                    {
                        break;
                    }

                    yield return enumerator.Current;
                }

                completed = true;
            }
            finally
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync();
                }

                _gate.Release();

                if (completed)
                {
                    _manager.ReportSuccess(_serverId);
                }
                else if (!cancellationToken.IsCancellationRequested)
                {
                    // 4xx (кроме 408/429) — вина клиента, endpoint жив (P2-4).
                    if (streamError is not LlmHttpStatusException { IsClientError: true })
                    {
                        _manager.ReportFailure(_serverId);
                    }
                }
            }
        }

        /// <summary>
        /// Аренда слота с таймаутом ожидания (волна 2, P2-6): насыщенный
        /// endpoint не должен вешать ход вечно — отказ с понятной ошибкой.
        /// </summary>
        private async Task AcquireSlotAsync(CancellationToken cancellationToken)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(_manager.SlotWaitTimeout);
            try
            {
                await _gate.AcquireAsync(_slotPriority, waitCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SlotWaitTimeoutException(
                    $"Нет свободного слота на endpoint '{_serverId}' " +
                    $"за {_manager.SlotWaitTimeout.TotalSeconds:F0}с");
            }
        }
    }
}