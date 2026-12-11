using System.Text;
using System.Text.Json;
using Shoggoth.Core.Events;
using Shoggoth.Core.Security;
using Shoggoth.Core.Storage;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Журнал событий: append-only JSONL (board/events.jsonl, §6.2/§8.2).
/// Единственный писатель — рантайм; битые строки пропускаются (журнал не падает).
/// </summary>
public sealed class FileEventLog : IEventLog, IDisposable
{
    private const string FileName = "board/events.jsonl";

    /// <summary>Порог ротации журнала по умолчанию (волна 2, P3-26): 10 МБ.</summary>
    public const long DefaultMaxFileSizeBytes = 10 * 1024 * 1024;

    /// <summary>Сколько архивов хранить (старшие удаляются).</summary>
    private const int MaxArchives = 3;

    private readonly JsonFileStore _store;
    private readonly object _gate = new();
    private readonly long _maxFileSizeBytes;
    private long _lastSeq;

    // Аудит (производительность): постоянный писатель вместо File.AppendAllText
    // на каждое событие — раньше каждый Append открывал/закрывал файл (тысячи
    // open/close при активной работе агентов). AutoFlush — каждая строка сразу
    // в ОС-буфер (краш не теряет журнал). Share-модули и ротацию см. GetWriter.
    private StreamWriter? _writer;
    private string? _writerPath;

    public FileEventLog(JsonFileStore store, long maxFileSizeBytes = DefaultMaxFileSizeBytes)
    {
        _store = store;
        _maxFileSizeBytes = maxFileSizeBytes;

        // Восстанавливаем счётчик последовательностей. Seq монотонно растёт по
        // цепочке файлов: максимум — в текущем журнале; если он ротирован и ещё
        // не пересоздан — в самом свежем архиве (иначе после рестарта в окне
        // между ротацией и первым Append seq начали бы дубликоваться).
        var current = _store.Resolve(FileName);
        var source = File.Exists(current) ? current : LatestArchivePath();
        if (source is not null)
        {
            foreach (var ev in ReadFile(source))
            {
                _lastSeq = Math.Max(_lastSeq, ev.Seq);
            }
        }
    }

    public void Append(DomainEvent ev)
    {
        lock (_gate)
        {
            // Хранилище закрыто (проект удалён) — журнал не пишем и не
            // пересоздаём писателя (иначе Directory.CreateDirectory в
            // GetWriter восставил бы удалённый каталог проекта).
            if (_store.IsClosed)
            {
                return;
            }

            ev.Seq = ++_lastSeq;
            RotateIfNeeded();
            var line = JsonSerializer.Serialize(ev, JsonFileStore.CompactOptions);
            // Цензура секретов (волна S, политика «секреты не персистятся»):
            // payload событий несёт тексты сообщений/отчётов/карточек — те же
            // credentials, что редактируются в history/inbox/attachments.
            // Raw- и JSON-escaped-варианты редактора покрывают формат строки.
            GetWriter().WriteLine(SecretRedactor.Redact(line));
        }
    }

    /// <summary>
    /// Постоянный писатель журнала (создаётся при первом Append, переиспользуется).
    /// Вызывается под _gate.
    /// </summary>
    private StreamWriter GetWriter()
    {
        var path = _store.Resolve(FileName);
        if (_writer is not null && string.Equals(_writerPath, path, StringComparison.Ordinal))
        {
            return _writer;
        }

        _writer?.Dispose();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // FileShare.ReadWrite|Delete: журнал читают другие экземпляры FileEventLog
        // (KanbanService при старте, UI) и его могут удалить/переместить извне
        // (тесты «рестарта», миграции). ReadWrite — потому что читатели открывают
        // файл с Share.ReadWrite (File.ReadLines с Share.Read дал бы sharing
        // violation против нашего Write-хендла). Штатная ротация закрывает
        // писатель до перемещения файла.
        var stream = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        _writerPath = path;
        return _writer;
    }

    public IReadOnlyList<DomainEvent> Read()
    {
        lock (_gate)
        {
            // D-14 (волна 4): цепочка архивов + текущий журнал. Иначе после первой
            // ротации страницы «События»/«Поиск» теряют всю историю. Файлы
            // хронологичны по метке в имени, seq монотонен по цепочке — порядок
            // склейки уже отсортирован.
            var result = new List<DomainEvent>();
            foreach (var file in ChainFiles())
            {
                result.AddRange(ReadFile(file));
            }

            return result;
        }
    }

    /// <summary>
    /// Ротация по размеру (волна 2, P3-26): events.jsonl → events-&lt;timestamp&gt;.jsonl,
    /// хранится последние <see cref="MaxArchives"/> архивов.
    /// </summary>
    private void RotateIfNeeded()
    {
        var path = _store.Resolve(FileName);
        if (!File.Exists(path) || new FileInfo(path).Length < _maxFileSizeBytes)
        {
            return;
        }

        // Писатель закрываем ДО перемещения: File.Move на открытый файл падает.
        // Следующий Append пересоздаст журнал (FileMode.Append создаст новый).
        _writer?.Dispose();
        _writer = null;
        _writerPath = null;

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

    /// <summary>Архивы (по имени = хронологически) + текущий журнал самым свежим.</summary>
    private IEnumerable<string> ChainFiles()
    {
        var dir = Path.GetDirectoryName(_store.Resolve(FileName))!;
        if (Directory.Exists(dir))
        {
            foreach (var archive in Directory.EnumerateFiles(dir, "events-*.jsonl")
                         .OrderBy(file => Path.GetFileName(file), StringComparer.Ordinal))
            {
                yield return archive;
            }
        }

        yield return _store.Resolve(FileName);
    }

    private string? LatestArchivePath()
    {
        var dir = Path.GetDirectoryName(_store.Resolve(FileName))!;
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "events-*.jsonl")
                .OrderByDescending(file => Path.GetFileName(file), StringComparer.Ordinal)
                .FirstOrDefault()
            : null;
    }

    private static IReadOnlyList<DomainEvent> ReadFile(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var result = new List<DomainEvent>();
        // Аудит: журнал может быть занят постоянным писателем (другой экземпляр
        // FileEventLog) — File.ReadLines (FileShare.Read) упал бы с sharing
        // violation. Открываем ReadWrite|Delete: сосуществуем с писателем и с
        // внешним удалением/перемещением файла.
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = reader.ReadLine()) is not null)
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

    /// <summary>
    /// Закрыть писатель журнала. DI-контейнер вызывает при остановке хоста
    /// (синглтон IDisposable); AutoFlush и так не теряет данные, диспоз —
    /// вежливость и детерминированность для тестов.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
            _writerPath = null;
        }
    }
}