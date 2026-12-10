using System.Collections.Concurrent;

namespace Shoggoth.Core.Concurrency;

/// <summary>
/// Словарь семафоров-гейтов с рефкаунтингом (D-11, аудит волны 4): записи
/// убираются из словаря, когда последний пользователь вышел, — словарь не растёт
/// с числом задач/агентов за жизнь процесса.
///
/// Протокол (гонки закрыты):
/// — Acquire: запись есть в словаре — инкрементим Users; если запись помечена
///   Removed — откатываемся и повторяем (создадим свежую запись).
/// — Release: декрементим Users; при нуле помечаем Removed и удаляем запись
///   из словаря ТОЛЬКО если Users снова 0 (перепроверка после установки флага —
///   иначе мог прийти новый пользователь).
/// — Наивный «CurrentCount == 1 → TryRemove» (предложение аудита) НЕ годится:
///   поток мог получить ссылку на гейт до удаления и захватить его после —
///   два гейта на один ключ сломают взаимное исключение.
/// </summary>
public sealed class RefCountedGates
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Число живых записей (для тестов/диагностики).</summary>
    public int Count => _entries.Count;

    /// <summary>Гейт по ключу (+1 пользователь). Освобождать через <see cref="Release"/>.</summary>
    public SemaphoreSlim Acquire(string key)
    {
        while (true)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                Interlocked.Increment(ref entry.Users);
                if (Volatile.Read(ref entry.Removed))
                {
                    // Запись удаляется — откат и повтор (создадим свежую).
                    Interlocked.Decrement(ref entry.Users);
                    TryRemoveIfUnused(key, entry);
                    continue;
                }

                return entry.Gate;
            }

            var fresh = new Entry();
            if (_entries.TryAdd(key, fresh))
            {
                Interlocked.Increment(ref fresh.Users);
                return fresh.Gate;
            }

            // Кто-то успел добавить — повторяем.
        }
    }

    /// <summary>Освободить гейт (−1 пользователь; при нуле запись удаляется).</summary>
    public void Release(string key, SemaphoreSlim gate)
    {
        if (!_entries.TryGetValue(key, out var entry) || !ReferenceEquals(entry.Gate, gate))
        {
            // Запись уже удалена/заменена — семафор просто освобождаем.
            ReleaseGate(gate);
            return;
        }

        ReleaseGate(gate);
        if (Interlocked.Decrement(ref entry.Users) == 0)
        {
            TryRemoveIfUnused(key, entry);
        }
    }

    /// <summary>
    /// gate.Release() с защитой от SemaphoreFullException: Acquire→Release без
    /// WaitAsync (регистрация без взаимного исключения) оставляет счётчик на
    /// максимуме — освоблять нечего. Под инвариантом взаимного исключения
    /// (Wait→критическая секция→Release) exception не возникает.
    /// </summary>
    private static void ReleaseGate(SemaphoreSlim gate)
    {
        try
        {
            gate.Release();
        }
        catch (SemaphoreFullException)
        {
            // Освобождения без захвата — no-op.
        }
    }

    private void TryRemoveIfUnused(string key, Entry entry)
    {
        Volatile.Write(ref entry.Removed, true);
        if (Volatile.Read(ref entry.Users) == 0)
        {
            // Удаляем только если в словаре всё ещё НАША запись (сравнение по
            // значению): за время проверки мог приехать новый пользователь.
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;

        // Не volatile-поле: доступ только через Volatile.Read/Write (иначе CS0420).
        public bool Removed;
    }
}
