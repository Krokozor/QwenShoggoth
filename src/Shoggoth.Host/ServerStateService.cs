using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Config;

namespace Shoggoth.Host;

/// <summary>
/// Единая точка «включён ли сервер в маршрутизацию» (SERVER_TOGGLE) для прямых
/// и гейтвеевых серверов. Владеет <see cref="ServerStateFile"/> (config/server-
/// states.json) и синхронизирует его с in-memory <see cref="ServerEndpoint.Enabled"/>:
///
/// • старт — применяет сохранённый Enabled к прямым эндпоинтам (до создания
///   SlotManager) и сидирует файл из servers.json при первом запуске;
/// • гейтвеевые эндпоинты рождаются асинхронно (GatewayDiscovery) — <see cref="ApplyTo"/>
///   навешивает на них сохранённый Enabled, иначе выключенность терялась на рестарте;
/// • toggle (<see cref="SetEnabled"/>) пишет и in-memory, и файл — виджет и настройки
///   дёргают один и тот же метод, поэтому они всегда синхронны;
/// • <see cref="MarkSeen"/> обновляет lastSeen (старт / почасово / переход в онлайн),
///   <see cref="PruneExpired"/> вычищает пропавших дольше TTL.
///
/// Потокобезопасен: состояние под собственным локом (toggle и фоновые обновления
/// из разных потоков).
/// </summary>
public sealed class ServerStateService
{
    private readonly SlotManager _slots;
    private readonly string _path;
    private readonly ServerStateFile _file;
    private readonly object _gate = new();

    public ServerStateService(SlotManager slots, string path, ServerStateFile? initial = null, Action<string>? warning = null)
    {
        _slots = slots;
        _path = path;
        _file = initial ?? ServerStateStore.Load(path, warning);
    }

    /// <summary>Сохранённое состояние (для диагностики/отладки).</summary>
    public ServerStateFile File => _file;

    /// <summary>
    /// Применить сохранённый Enabled к эндпоинту. Нет записи — оставляем как есть
    /// (дефолт true задаёт сам эндпоинт). Вызывается для прямых на старте и для
    /// гейтвеевых при создании.
    /// </summary>
    public void ApplyTo(ServerEndpoint endpoint)
    {
        lock (_gate)
        {
            if (_file.States.TryGetValue(endpoint.Id, out var state))
            {
                endpoint.Enabled = state.Enabled;
            }
        }
    }

    /// <summary>
    /// Сохранённый Enabled для id (true, если записи нет — новый сервер по умолчанию
    /// включён). Гейтвеевые эндпоинты берут отсюда Enabled при создании.
    /// </summary>
    public bool IsEnabled(string id)
    {
        lock (_gate)
        {
            return !_file.States.TryGetValue(id, out var state) || state.Enabled;
        }
    }

    /// <summary>
    /// Toggle сервера: in-memory (SlotManager, бросает EnabledChanged → UI перерисовывается)
    /// + персист в server-states.json. Единственная точка toggle'а — виджет и настройки
    /// зовут только её, поэтому расхождения «включён в одном, выключен в другом» больше нет.
    /// </summary>
    public void SetEnabled(string id, bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            // Мутация слота и файла под ОДНОЙ блокировкой: два конкурентных toggle
            // сериализуются, in-memory и дисковое состояние всегда сходятся
            // (issue #131). Слот мутируется тихо (TrySetEnabled) — уведомление
            // бросается после выхода из блокировки, чтобы обработчик подписчика
            // не мог заблокироваться на конкурентном SetEnabled (дедлок).
            _slots.TrySetEnabled(id, enabled, out changed);
            if (!_file.States.TryGetValue(id, out var state))
            {
                state = new ServerState { Kind = KindOf(id) };
                _file.States[id] = state;
            }

            state.Enabled = enabled;
            state.LastSeen = DateTimeOffset.UtcNow;
            // Согласованный снимок под блокировкой (Save сериализует _file под ним).
            Save();
        }

        if (changed) _slots.NotifyEnabledChanged();
    }

    /// <summary>Отметить сервер замеченным (обновить lastSeen для отсчёта TTL).</summary>
    public void MarkSeen(string id, string kind)
    {
        lock (_gate)
        {
            if (!_file.States.TryGetValue(id, out var state))
            {
                state = new ServerState { Kind = kind };
                _file.States[id] = state;
            }

            state.Kind = kind;
            state.LastSeen = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// Сидирует состояние из прямых эндпоинтов при ПЕРВОМ запуске (нет файла) —
    /// иначе выключенные в servers.json серверы воскресли бы как включённые.
    /// Возвращает true, если файл был засеяны (нужно сохранить).
    /// </summary>
    public bool SeedFromDirect(IReadOnlyList<ServerEndpoint> directEndpoints)
    {
        lock (_gate)
        {
            if (_file.States.Count > 0)
            {
                return false; // уже есть состояние — не затираем
            }

            foreach (var endpoint in directEndpoints)
            {
                _file.States[endpoint.Id] = new ServerState
                {
                    Enabled = endpoint.Enabled,
                    Kind = ServerKind.Direct,
                    LastSeen = DateTimeOffset.UtcNow,
                };
            }

            return _file.States.Count > 0;
        }
    }

    /// <summary>Вычистить пропавших дольше TTL. Возвращает число вычищенных.</summary>
    public int PruneExpired()
    {
        int removed;
        lock (_gate)
        {
            removed = ServerStateStore.Prune(_file, DateTimeOffset.UtcNow);
        }

        if (removed > 0)
        {
            Save();
        }

        return removed;
    }

    /// <summary>Персистить состояние на диск (согласованный снимок под блокировкой).</summary>
    public void Save()
    {
        // Сериализация под _gate: конкурентная мутация состояний (toggle/MarkSeen/
        // prune из других потоков) не может поймать полувыверенное состояние файла
        // (issue #131 — Save раньше передавал ссылку на изменяемый _file).
        lock (_gate)
        {
            ServerStateStore.Save(_path, _file);
        }
    }

    private string KindOf(string id) =>
        _slots.Endpoints.Any(e => e.Id == id && e.GatewayManaged)
            ? ServerKind.Gateway
            : ServerKind.Direct;
}