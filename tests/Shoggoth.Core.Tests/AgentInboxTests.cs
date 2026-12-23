using System.Collections.Concurrent;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// AgentInbox (DESIGN.md §7): порядок персистентности <see cref="AgentInbox.EnqueueToAgent"/>
/// (аудит #137) — сначала файл (источник истины), потом зеркало в памяти.
/// </summary>
public class AgentInboxTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_inbox_" + Guid.NewGuid().ToString("N")[..8]);

    public AgentInboxTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (Exception)
        {
            // Уборка фикстуры — не критична.
        }
    }

    [Fact]
    public void EnqueueToAgent_SaveInboxFails_MessageNotLeftInMemory()
    {
        // #137: EnqueueToAgent ставил сообщение в память ДО записи файла. При
        // сбое записи скрытая копия оставалась в очереди и следующая PersistInbox
        // «доставляла» её попутно со следующим сообщением (отчёт воркера +
        // уведомление рантайма об ошибке — директору оба). Теперь: сначала файл,
        // потом память — при сбое сообщение в очередь не попадает.
        var sessions = new ConcurrentDictionary<AgentId, AgentSession>();
        var directorId = AgentId.New();
        var director = new AgentSession
        {
            Agent = new Agent { Id = directorId, Name = "Dir", ProfileId = "worker" },
            Profile = new AgentProfile { Id = "worker", Name = "Worker", SystemPrompt = "x" },
        };
        sessions[directorId] = director;

        var store = new FailingInboxStore();
        using var events = new FileEventLog(new JsonFileStore(_root));
        var inbox = new AgentInbox(
            sessions, store, events, new AgentLinkTracker(), _ => { }, () => { });

        store.FailSaveInbox = true;
        Assert.Throws<IOException>(() => inbox.EnqueueToAgent(
            directorId, new InboxMessage("отчёт", "agent:worker", DateTimeOffset.UtcNow)));

        // Сообщение не попало в память — скрытой копии «доставить» нечем.
        Assert.Empty(director.Inbox);

        store.FailSaveInbox = false;
        inbox.EnqueueToAgent(
            directorId, new InboxMessage("уведомление", "runtime", DateTimeOffset.UtcNow));

        // В памяти и в файле только уведомление: отклонённый отчёт не доставлен.
        Assert.Single(director.Inbox);
        Assert.Equal("уведомление", director.Inbox.Peek().Text);
        Assert.Single(store.Saved, m => m.Text == "уведомление");
        Assert.DoesNotContain(store.Saved, m => m.Text == "отчёт");
    }

    /// <summary>
    /// Заглушка IAgentStore: смысл только в SaveInbox (единственный стор-вызов
    /// EnqueueToAgent), остальное — NotImplementedException (тест их не дёргает).
    /// </summary>
    private sealed class FailingInboxStore : IAgentStore
    {
        public bool FailSaveInbox { get; set; }

        /// <summary>Всё, что успешно записано через SaveInbox (по вызовам).</summary>
        public List<InboxMessage> Saved { get; } = [];

        public bool IsClosed => false;

        public void SaveInbox(string agentId, IReadOnlyList<InboxMessage> messages)
        {
            if (FailSaveInbox)
            {
                throw new IOException("inbox write failed");
            }

            Saved.AddRange(messages);
        }

        public AgentStateRecord? LoadState(string agentId) => throw new NotImplementedException();
        public IReadOnlyList<AgentStateRecord> LoadAllStates() => throw new NotImplementedException();
        public void SaveState(AgentStateRecord record) => throw new NotImplementedException();
        public IReadOnlyList<ChatMessage> LoadHistory(string agentId) => throw new NotImplementedException();
        public void SaveHistory(string agentId, IReadOnlyList<ChatMessage> messages) => throw new NotImplementedException();
        public void AppendHistory(string agentId, IReadOnlyList<ChatMessage> messages) => throw new NotImplementedException();
        public IReadOnlyList<InboxMessage> LoadInbox(string agentId) => throw new NotImplementedException();
        public AgentLayers? LoadLayers(string agentId) => throw new NotImplementedException();
        public void SaveLayers(string agentId, AgentLayers layers) => throw new NotImplementedException();
        public TodoList? LoadTodo(string agentId) => throw new NotImplementedException();
        public void SaveTodo(string agentId, TodoList list) => throw new NotImplementedException();
        public void BackupHistory(string agentId) => throw new NotImplementedException();
        public string ResolveAgentPath(string agentId, string relativePath) => throw new NotImplementedException();
        public string SaveAttachment(string agentId, string content) => throw new NotImplementedException();
        public string SaveUpload(string agentId, string fileName, byte[] content) => throw new NotImplementedException();
        public byte[]? ReadDataFile(string dataRootRelativePath) => throw new NotImplementedException();
    }
}