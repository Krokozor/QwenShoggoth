using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using System.Text.Json;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Закреплённые файлы (WORKSPACE_V2): директор (или человек) пинит файлы,
/// которые важно держать на виду; панель закреплённых файлов рендерит их и
/// открывает ридером. Персистится в JSON (data/pinned-files.json).
///
/// Пин бывает двух видов:
/// — проектный (AgentId = null): файл с ДИСКА (пикер в UI), документация
///   проекта; Path — абсолютный. Первое сообщение каждому агенту получает
///   список закреплённых файлов (AgentInbox.Send).
/// — агентный (AgentId задан): файл отчёта из рабочей директории агента
///   (тулза pin_file директора); Path — относительный от WorkDir агента.
/// </summary>
public sealed class PinnedFilesService
{
    private readonly object _gate = new();
    private readonly List<PinnedFile> _pins = [];
    private readonly string? _filePath;
    private readonly Action<string>? _warning;
    private volatile bool _closed;

    public PinnedFilesService(string? filePath = null, Action<string>? warning = null)
    {
        _filePath = filePath;
        _warning = warning;
        Load();
    }

    /// <summary>
    /// Закрыть персистентность (проект удаляется — ClosePersistence контейнера):
    /// Save становится no-op. AtomicFile.WriteAllText СОЗДАЁТ каталог при
    /// записи, и запоздалый пин идущего хода (тулза pin_file) восставил бы
    /// удалённый каталог проекта — «зомби-каталог».
    /// </summary>
    public void Close() => _closed = true;

    public IReadOnlyList<PinnedFile> List()
    {
        lock (_gate)
        {
            return _pins.ToList();
        }
    }

    /// <summary>
    /// Закрепить файл. Дубликат (тот же агент+путь) игнорируется.
    /// agentId = null/пусто — проектный пин (документация с диска).
    /// </summary>
    public bool Pin(string? agentId, string path, string actor)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalizedAgentId = Normalize(agentId);
        lock (_gate)
        {
            if (_pins.Any(p => p.AgentId == normalizedAgentId && p.Path == path))
            {
                return false;
            }

            _pins.Add(new PinnedFile(normalizedAgentId, path, actor, DateTimeOffset.UtcNow));
            Save();
            return true;
        }
    }

    public bool Unpin(string? agentId, string path)
    {
        var normalizedAgentId = Normalize(agentId);
        lock (_gate)
        {
            var removed = _pins.RemoveAll(
                p => p.AgentId == normalizedAgentId && p.Path == path) > 0;
            if (removed)
            {
                Save();
            }

            return removed;
        }
    }

    /// <summary>Пустой/пробельный agentId → null (проектный пин).</summary>
    private static string? Normalize(string? agentId) =>
        string.IsNullOrWhiteSpace(agentId) ? null : agentId;

    private void Load()
    {
        if (_filePath is null || !File.Exists(_filePath))
        {
            return;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<List<PinnedFile>>(
                File.ReadAllText(_filePath), DomainJson.Options);
            if (loaded is not null)
            {
                _pins.AddRange(loaded);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // D-15 (волна 4): битый файл или сбой IO не должен ронять старт хоста
            // (конструктор вызывается при разрешении DI) — начинаем с пустого списка.
            _warning?.Invoke($"pinned-files.json: {ex.Message}");
        }
    }

    private void Save()
    {
        if (_filePath is null || _closed)
        {
            return; // закрыто (проект удаляется) — персист no-op
        }

        AtomicFile.WriteAllText(
            _filePath, JsonSerializer.Serialize(_pins, DomainJson.Options));
    }
}

/// <summary>
/// Закреплённый файл. AgentId = null — проектный пин (документация с диска,
/// Path абсолютный); иначе — файл отчёта из рабочей директории агента
/// (Path относительный от WorkDir).
/// </summary>
public sealed record PinnedFile(
    string? AgentId,
    string Path,
    string Actor,
    DateTimeOffset PinnedAt);