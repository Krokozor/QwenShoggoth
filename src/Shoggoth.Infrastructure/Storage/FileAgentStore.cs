using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Storage;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Файловое хранилище агента (DESIGN.md §8.2): agents/<id>/state.json,
/// history.jsonl, inbox.jsonl, layers.json. История и inbox — JSONL (запись
/// в строку), перезаписываются целиком атомарно (AtomicFile). Битые строки
/// пропускаются, битый state.json → null (§16.16).
/// </summary>
public sealed class FileAgentStore : IAgentStore
{
    private readonly JsonFileStore _store;
    private readonly object _gate = new();

    public FileAgentStore(JsonFileStore store) => _store = store;

    private static string AgentDir(string agentId) => Path.Combine("agents", agentId);

    public AgentStateRecord? LoadState(string agentId)
    {
        lock (_gate)
        {
            return _store.Read<AgentStateRecord>(Path.Combine(AgentDir(agentId), "state.json"));
        }
    }

    public IReadOnlyList<AgentStateRecord> LoadAllStates()
    {
        lock (_gate)
        {
            var root = _store.Resolve("agents");
            if (!Directory.Exists(root))
            {
                return [];
            }

            var result = new List<AgentStateRecord>();
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var stateFile = Path.Combine(dir, "state.json");
                if (!File.Exists(stateFile))
                {
                    continue;
                }

                var record = _store.Read<AgentStateRecord>(
                    Path.GetRelativePath(_store.Root, stateFile));
                if (record is not null)
                {
                    result.Add(record);
                }
            }

            return result;
        }
    }

    public void SaveState(AgentStateRecord record)
    {
        lock (_gate)
        {
            _store.Write(Path.Combine(AgentDir(record.Id), "state.json"), record);
        }
    }

    public IReadOnlyList<ChatMessage> LoadHistory(string agentId) =>
        ReadJsonl<ChatMessage>(Path.Combine(AgentDir(agentId), "history.jsonl"));

    public void SaveHistory(string agentId, IReadOnlyList<ChatMessage> messages) =>
        WriteJsonl(Path.Combine(AgentDir(agentId), "history.jsonl"), messages);

    public IReadOnlyList<InboxMessage> LoadInbox(string agentId) =>
        ReadJsonl<InboxMessage>(Path.Combine(AgentDir(agentId), "inbox.jsonl"));

    public void SaveInbox(string agentId, IReadOnlyList<InboxMessage> messages) =>
        WriteJsonl(Path.Combine(AgentDir(agentId), "inbox.jsonl"), messages);

    public AgentLayers? LoadLayers(string agentId)
    {
        lock (_gate)
        {
            return _store.Read<AgentLayers>(Path.Combine(AgentDir(agentId), "layers.json"));
        }
    }

    public void SaveLayers(string agentId, AgentLayers layers)
    {
        lock (_gate)
        {
            _store.Write(Path.Combine(AgentDir(agentId), "layers.json"), layers);
        }
    }

    public void BackupHistory(string agentId)
    {
        lock (_gate)
        {
            var source = _store.Resolve(Path.Combine(AgentDir(agentId), "history.jsonl"));
            if (!File.Exists(source))
            {
                return;
            }

            var backup = _store.Resolve(Path.Combine(AgentDir(agentId), "history.backup.jsonl"));
            File.Copy(source, backup, overwrite: true);
        }
    }

    public string ResolveAgentPath(string agentId, string relativePath) =>
        _store.Resolve(Path.Combine(AgentDir(agentId), relativePath));

    public string SaveAttachment(string agentId, string content)
    {
        lock (_gate)
        {
            var name = $"att_{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{Guid.NewGuid().ToString("N")[..8]}.txt";
            var relative = Path.Combine(AgentDir(agentId), "attachments", name);
            _store.WriteText(relative, content);
            return _store.Resolve(relative);
        }
    }

    private IReadOnlyList<T> ReadJsonl<T>(string relativePath)
    {
        lock (_gate)
        {
            var text = _store.ReadText(relativePath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            var result = new List<T>();
            foreach (var line in text.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var item = JsonSerializer.Deserialize<T>(line.Trim(), JsonFileStore.CompactOptions);
                    if (item is not null)
                    {
                        result.Add(item);
                    }
                }
                catch (JsonException)
                {
                    // Битая строка — пропускаем (§16.16).
                }
            }

            return result;
        }
    }

    private void WriteJsonl<T>(string relativePath, IReadOnlyList<T> items)
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            foreach (var item in items)
            {
                sb.Append(JsonSerializer.Serialize(item, JsonFileStore.CompactOptions));
                sb.Append('\n');
            }

            _store.WriteText(relativePath, sb.ToString());
        }
    }
}