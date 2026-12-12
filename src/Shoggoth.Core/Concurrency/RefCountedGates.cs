namespace Shoggoth.Core.Concurrency;

/// <summary>
/// Один семафор на ключ, пока есть владелец или ожидающие (D-11).
/// Регистрация и удаление атомарны относительно друг друга. Блокировка словаря
/// не удерживается при ожидании семафора или работе с агентом/задачей.
/// </summary>
public sealed class RefCountedGates
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Число живых записей (для тестов/диагностики).</summary>
    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    /// <summary>Захватить семафор. При успехе вызвать <see cref="Release"/> в finally.</summary>
    public async Task<SemaphoreSlim> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var gate = Acquire(key);
        try
        {
            await gate.WaitAsync(cancellationToken);
            return gate;
        }
        catch
        {
            // Захвата не было. Release здесь впустил бы следующего в занятую секцию.
            Unregister(key, gate);
            throw;
        }
    }

    /// <summary>Зарегистрировать пользователя без ожидания. Для отменяемого ожидания использовать <see cref="AcquireAsync"/>.</summary>
    public SemaphoreSlim Acquire(string key)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }
            entry.Users++;
            return entry.Gate;
        }
    }

    /// <summary>Освободить семафор и снять регистрацию пользователя.</summary>
    public void Release(string key, SemaphoreSlim gate)
    {
        try
        {
            gate.Release();
        }
        catch (SemaphoreFullException)
        {
            // Совместимость с парой Acquire/Release без ожидания на свободном семафоре.
        }
        Unregister(key, gate);
    }

    private void Unregister(string key, SemaphoreSlim gate)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out var entry) || !ReferenceEquals(entry.Gate, gate))
                return;

            entry.Users--;
            if (entry.Users == 0)
                _entries.Remove(key);
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }
}
