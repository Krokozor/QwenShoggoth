namespace Shoggoth.Core.Slots;

public sealed partial class SlotManager
{
    // Два независимых выключателя способа подключения (config/routing.json,
    // RoutingConfig): комбинация — это старый трёхпозиционный ServerRoute
    // (вкл+выкл = Напрямую, выкл+вкл = Гейтвей, вкл+вкл = Оба).
    private bool _directEnabled = true;
    private bool _gatewayEnabled = true;

    public bool DirectEnabled { get { lock (_gate) return _directEnabled; } }
    public bool GatewayEnabled { get { lock (_gate) return _gatewayEnabled; } }

    /// <summary>Серверы для выбора в текущем режиме. Для сохранения настроек нужен полный список Endpoints.</summary>
    public IReadOnlyList<ServerEndpoint> RoutedEndpoints
    {
        get
        {
            lock (_gate)
            {
                return _endpoints.Where(Allows).ToArray();
            }
        }
    }

    /// <summary>Переключает способы подключения; хотя бы один обязан остаться включённым.</summary>
    public void SetRouting(bool direct, bool gateway)
    {
        if (!direct && !gateway)
            throw new ArgumentException("Хотя бы один способ подключения должен быть включён.");
        lock (_gate)
        {
            if (_directEnabled == direct && _gatewayEnabled == gateway) return;
            _directEnabled = direct;
            _gatewayEnabled = gateway;
            foreach (var endpoint in _endpoints)
            {
                if (!Allows(endpoint))
                {
                    _gates[endpoint.Id].RejectWaiters();
                }
            }
        }
    }

    private bool Allows(ServerEndpoint endpoint) =>
        endpoint.GatewayOnline && (endpoint.GatewayManaged ? _gatewayEnabled : _directEnabled);

    private bool RouteAllows(string serverId)
    {
        lock (_gate)
        {
            var endpoint = _endpoints.Find(e => e.Id == serverId);
            return endpoint is null || Allows(endpoint);
        }
    }

    // Регистрация в очереди и смена маршрута исключают друг друга.
    // Само ожидание идёт вне лока SlotManager.
    private Task AcquireForRouteAsync(string serverId, PriorityGate gate, int priority, string? agentId, CancellationToken token)
    {
        lock (_gate)
        {
            if (!RouteAllows(serverId))
            {
                throw new InvalidOperationException("Маршрут изменён. Выберите сервер заново.");
            }
            return gate.AcquireAsync(priority, agentId, token);
        }
    }

    /// <summary>Применяет целый снимок шлюза, сохраняя аренды, пины и ручные выключатели.</summary>
    public void SyncGateway(IReadOnlyList<(ServerEndpoint Endpoint, int Free)> snapshot)
    {
        // Ошибка в последней строке не должна оставить частично применённый снимок.
        foreach (var (endpoint, free) in snapshot)
        {
            if (!endpoint.GatewayManaged || endpoint.MaxParallel < 1 || free < 0 || free > endpoint.MaxParallel)
                throw new ArgumentException("Некорректный снимок шлюза", nameof(snapshot));
        }

        lock (_gate)
        {
            var seen = new HashSet<string>();
            foreach (var (next, free) in snapshot)
            {
                var existing = _endpoints.Find(e => e.Id == next.Id);
                if (existing is { GatewayManaged: false } ||
                    _endpoints.Any(e => !e.GatewayManaged && e.BaseUrl.TrimEnd('/') == next.BaseUrl))
                    continue;

                if (existing is null)
                {
                    AddEndpoint(next);
                }
                else
                {
                    // При смене ключа не переиспользуем клиента со старыми учётными данными.
                    if (existing.ApiKey != next.ApiKey || existing.BaseUrl != next.BaseUrl)
                    {
                        next.Enabled = existing.Enabled;
                        _endpoints[_endpoints.IndexOf(existing)] = next;
                        _onClientEvict?.Invoke(existing.BaseUrl);
                    }
                    else
                    {
                        existing.MaxParallel = next.MaxParallel;
                        existing.ContextLimit = next.ContextLimit;
                        existing.GatewayHints = next.GatewayHints;
                        existing.GatewayOnline = true;
                    }
                }
                seen.Add(next.Id);
                _gates[next.Id].UpdateRemoteCapacity(next.MaxParallel, free);
            }

            foreach (var old in _endpoints.Where(e => e.GatewayManaged && !seen.Contains(e.Id)))
            {
                old.GatewayOnline = false;
                old.GatewayHints = [];
                _gates[old.Id].RejectWaiters();
                _gates[old.Id].UpdateRemoteCapacity(0, 0);
            }
        }
    }
}
