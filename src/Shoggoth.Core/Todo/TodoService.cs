using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Todo;

/// <summary>
/// TODO-планы агентов (AGENT_TODO.md): единственная точка мутаций todo.json —
/// тулза todo_write (source=agent) и UI/API (source=user). Хранение — через
/// IAgentStore (атомарно, «пустой список удаляет файл»); каждое изменение —
/// домен-событие todo.updated в журнал + событие <see cref="Changed"/> для
/// live-обновления UI. Паттерн KanbanService: мутация под лока, событие ВНЕ
/// лока (код UI-подписчика не исполняется под локом сервиса), исключения
/// подписчиков изолированы и логируются (D-8).
/// </summary>
public sealed class TodoService
{
    private readonly IAgentStore _store;
    private readonly IEventLog _events;
    private readonly object _gate = new();

    public TodoService(IAgentStore store, IEventLog events)
    {
        _store = store;
        _events = events;
    }

    /// <summary>
    /// TODO-план агента сохранён (id агента). Подписчик (LiveHub) перерисовывает
    /// UI; свои сейвы не гасятся — перерисовка идемпотентна (в отличие от QP,
    /// где флаг _savingFromUi спасал фокус TextBox'а: у нас Blazor и @onchange).
    /// </summary>
    public event Action<AgentId>? Changed;

    /// <summary>План агента; null — файла нет (плана нет). Пустые пункты отфильтрованы.</summary>
    public TodoList? Get(AgentId agentId) => Sanitize(_store.LoadTodo(agentId.Value));

    /// <summary>
    /// Записать весь список (полное замещение — семантика opencode todo_write).
    /// Пустой список удаляет файл. Source: TodoList.SourceAgent / SourceUser.
    /// </summary>
    public TodoList Write(AgentId agentId, IReadOnlyList<TodoItem> items, string source)
    {
        TodoList list;
        lock (_gate)
        {
            list = Mutate(agentId, new TodoList { Items = SanitizeItems(items) }, source);
        }

        RaiseChanged(agentId);
        return list;
    }

    // ── Операции UI (source=user) ─────────────────────────────────────────

    /// <summary>Добавить пункт в конец (пустой текст — игнор).</summary>
    public bool Add(AgentId agentId, string text)
    {
        text = text?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        lock (_gate)
        {
            var list = _store.LoadTodo(agentId.Value) ?? new TodoList();
            list.Items.Add(new TodoItem { Content = text });
            Mutate(agentId, list, TodoList.SourceUser);
        }

        RaiseChanged(agentId);
        return true;
    }

    /// <summary>Удалить пункт по индексу (0-based). Неверный индекс — false.</summary>
    public bool Remove(AgentId agentId, int index)
    {
        bool changed = false;
        lock (_gate)
        {
            var list = _store.LoadTodo(agentId.Value);
            if (list is not null && index >= 0 && index < list.Items.Count)
            {
                list.Items.RemoveAt(index);
                Mutate(agentId, list, TodoList.SourceUser);
                changed = true;
            }
        }

        if (changed)
        {
            RaiseChanged(agentId);
        }

        return changed;
    }

    /// <summary>Сменить статус пункта (0-based). Без изменения — тихий успех.</summary>
    public bool SetStatus(AgentId agentId, int index, TodoStatus status)
    {
        bool changed = false;
        bool valid = false;
        lock (_gate)
        {
            var list = _store.LoadTodo(agentId.Value);
            if (list is not null && index >= 0 && index < list.Items.Count)
            {
                valid = true;
                if (list.Items[index].Status != status)
                {
                    list.Items[index].Status = status;
                    Mutate(agentId, list, TodoList.SourceUser);
                    changed = true;
                }
            }
        }

        if (changed)
        {
            RaiseChanged(agentId);
        }

        return valid;
    }

    /// <summary>
    /// Изменить текст пункта (0-based). Пустой текст удаляет пункт (правило QP:
    /// пустые пункты не живут). Без изменения — тихий успех.
    /// </summary>
    public bool EditText(AgentId agentId, int index, string text)
    {
        text = text?.Trim() ?? string.Empty;
        bool changed = false;
        bool valid = false;
        lock (_gate)
        {
            var list = _store.LoadTodo(agentId.Value);
            if (list is not null && index >= 0 && index < list.Items.Count)
            {
                valid = true;
                if (text.Length == 0)
                {
                    list.Items.RemoveAt(index);
                    Mutate(agentId, list, TodoList.SourceUser);
                    changed = true;
                }
                else if (list.Items[index].Content != text)
                {
                    list.Items[index].Content = text;
                    Mutate(agentId, list, TodoList.SourceUser);
                    changed = true;
                }
            }
        }

        if (changed)
        {
            RaiseChanged(agentId);
        }

        return valid;
    }

    /// <summary>Очистить план (удаляет файл: «нет файла — нет списка»).</summary>
    public bool Clear(AgentId agentId)
    {
        bool changed = false;
        lock (_gate)
        {
            var list = _store.LoadTodo(agentId.Value);
            if (list is not null && list.Items.Count > 0)
            {
                list.Items.Clear();
                Mutate(agentId, list, TodoList.SourceUser);
                changed = true;
            }
        }

        if (changed)
        {
            RaiseChanged(agentId);
        }

        return changed;
    }

    // ── Внутреннее ────────────────────────────────────────────────────────

    /// <summary>
    /// Штамп источника/времени + сохранение + домен-событие. Вызывать ПОД
    /// _gate; Changed подписчики вызываются снаружи (см. RaiseChanged).
    /// </summary>
    private TodoList Mutate(AgentId agentId, TodoList list, string source)
    {
        list.LastModifiedBy = source;
        list.UpdatedAt = DateTimeOffset.UtcNow;
        list.Items = SanitizeItems(list.Items);
        _store.SaveTodo(agentId.Value, list);

        try
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.TodoUpdated,
                PayloadJson = JsonSerializer.Serialize(
                    new
                    {
                        agent = agentId.Value,
                        source,
                        done = list.DoneCount,
                        total = list.Items.Count,
                    },
                    DomainJson.Options),
                Actor = source == TodoList.SourceUser ? Actors.Human : Actors.Agent(agentId.Value),
            });
        }
        catch
        {
            // Журнал событий сломан — мутация плана не должна падать.
        }

        return list;
    }

    private void RaiseChanged(AgentId agentId) =>
        SafeEvents.Invoke(Changed, agentId, OnEventError);

    /// <summary>D-8: исключение подписчика Changed — в журнал, не в вызывающего.</summary>
    private void OnEventError(Exception ex)
    {
        try
        {
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.SystemEventError,
                PayloadJson = JsonSerializer.Serialize(
                    new { error = ex.Message, subsystem = "todo" }, DomainJson.Options),
                Actor = Actors.System,
            });
        }
        catch
        {
            // Сам журнал сломан — события не должны бросать повторно.
        }
    }

    private static TodoList? Sanitize(TodoList? list)
    {
        if (list is null)
        {
            return null;
        }

        list.Items = SanitizeItems(list.Items);
        return list;
    }

    /// <summary>Пустые/whitespace-тексты не живут (правило QP TodoStore).</summary>
    private static List<TodoItem> SanitizeItems(IReadOnlyList<TodoItem>? items) =>
        items?.Where(i => i is not null && !string.IsNullOrWhiteSpace(i.Content))
            .Select(i => new TodoItem { Content = i.Content.Trim(), Status = i.Status })
            .ToList() ?? [];
}