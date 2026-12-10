using System.Text;
using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Storage;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Журнал событий: append-only JSONL (board/events.jsonl, §6.2/§8.2).
/// Единственный писатель — рантайм; битые строки пропускаются (журнал не падает).
/// </summary>
public sealed class FileEventLog : IEventLog
{
    private const string FileName = "board/events.jsonl";

    /// <summary>Порог ротации журнала (волна 2, P3-26): 10 МБ.</summary>
    private const long MaxFileSizeBytes = 10 * 1024 * 1024;

    /// <summary>Сколько архивов хранить (старшие удаляются).</summary>
    private const int MaxArchives = 3;

    private readonly JsonFileStore _store;
    private readonly object _gate = new();
    private long _lastSeq;

    public FileEventLog(JsonFileStore store)
    {
        _store = store;
        // Восстанавливаем счётчик последовательностей из существующего журнала.
        foreach (var ev in ReadAll())
        {
            _lastSeq = Math.Max(_lastSeq, ev.Seq);
        }
    }

    public void Append(DomainEvent ev)
    {
        lock (_gate)
        {
            ev.Seq = ++_lastSeq;
            RotateIfNeeded();
            var line = JsonSerializer.Serialize(ev, JsonFileStore.CompactOptions);
            var path = _store.Resolve(FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
        }
    }

    public IReadOnlyList<DomainEvent> Read()
    {
        lock (_gate)
        {
            return ReadAll();
        }
    }

    /// <summary>
    /// Ротация по размеру (волна 2, P3-26): events.jsonl → events-&lt;timestamp&gt;.jsonl,
    /// хранится последние <see cref="MaxArchives"/> архивов. Read() видит только
    /// текущий журнал — страницы UI читают bounded-объём.
    /// </summary>
    private void RotateIfNeeded()
    {
        var path = _store.Resolve(FileName);
        if (!File.Exists(path) || new FileInfo(path).Length < MaxFileSizeBytes)
        {
            return;
        }

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var archivePath = _store.Resolve($"board/events-{stamp}.jsonl");
        try
        {
            File.Move(path, archivePath);
        }
        catch (IOException)
        {
            // Журнал занят — ротация в следующий раз.
            return;
        }

        PruneArchives();
    }

    private void PruneArchives()
    {
        var dir = Path.GetDirectoryName(_store.Resolve(FileName))!;
        var stale = Directory.EnumerateFiles(dir, "events-*.jsonl")
            .OrderByDescending(file => file, StringComparer.Ordinal)
            .Skip(MaxArchives)
            .ToList();
        foreach (var file in stale)
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // не критично — удалим в следующий раз
            }
        }
    }

    private IReadOnlyList<DomainEvent> ReadAll()
    {
        var path = _store.Resolve(FileName);
        if (!File.Exists(path))
        {
            return [];
        }

        var result = new List<DomainEvent>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var ev = JsonSerializer.Deserialize<DomainEvent>(line, JsonFileStore.CompactOptions);
                if (ev is not null)
                {
                    result.Add(ev);
                }
            }
            catch (JsonException)
            {
                // Битая строка — пропускаем (журнал append-only, история цела).
            }
        }

        return result;
    }
}