using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Закреплённые файлы в ПЕРВОМ сообщении (WORKSPACE_V2): директор и
/// субагенты получают список документации сразу — не пересказывая её в
/// каждом задании. Механизм — AgentInbox.Send (единственная точка входа
/// сообщений: UI, API, тулзы, runtime-уведомления).
/// </summary>
public class PinnedFirstMessageTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_pinmsg_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly PinnedFilesService _pinned;
    private readonly ScriptedLlmClient _llm = new();
    private readonly AgentSupervisor _supervisor;
    /// <summary>#123: корень проекта (живой провайдер для AgentInbox — относительные
    /// пути пинов резвятся от него). Null — папка не задана.</summary>
    private string? _projectWorkDir;

    public PinnedFirstMessageTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _pinned = new PinnedFilesService();
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        _supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), _events, slots,
            pinnedFiles: _pinned, projectWorkDir: () => _projectWorkDir);
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        _supervisor.RegisterProfile(new AgentProfile
        {
            Id = "director",
            Name = "Director",
            SystemPrompt = "Ты — директор.",
        });
    }

    private AgentId Spawn(string profile = "worker", string name = "A") =>
        _supervisor.Spawn(profile, name);

    [Fact]
    public void FirstMessage_WithPinnedFiles_AppendsList()
    {
        var id = Spawn();
        _pinned.Pin(null, @"V:\docs\arch.md", "human");
        _pinned.Pin(null, @"V:\docs\api.md", "human");

        _supervisor.Send(id, "Начинай работу");

        var text = Assert.Single(_supervisor.GetSession(id).Inbox).Text;
        Assert.Contains("Начинай работу", text, StringComparison.Ordinal);
        Assert.Contains("[Закреплённые файлы проекта", text, StringComparison.Ordinal);
        Assert.Contains(@"- V:\docs\arch.md", text, StringComparison.Ordinal);
        Assert.Contains(@"- V:\docs\api.md", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectorFirstMessage_WithPinnedFiles_AppendsList()
    {
        // Требование владельца: первое сообщение ДИРЕКТОРУ — со списком.
        var id = Spawn("director", "Директор");
        _pinned.Pin(null, @"V:\docs\arch.md", "human");

        _supervisor.Send(id, "Проект запущен", from: "human");

        var text = Assert.Single(_supervisor.GetSession(id).Inbox).Text;
        Assert.Contains(@"- V:\docs\arch.md", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SecondMessage_NoPinnedBlock()
    {
        var id = Spawn();
        _pinned.Pin(null, @"V:\docs\arch.md", "human");

        _supervisor.Send(id, "Первое");
        _supervisor.Send(id, "Второе");

        var inbox = _supervisor.GetSession(id).Inbox.ToList();
        Assert.Equal(2, inbox.Count);
        Assert.Contains("[Закреплённые файлы проекта", inbox[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[Закреплённые файлы проекта", inbox[1].Text, StringComparison.Ordinal);
        Assert.Equal("Второе", inbox[1].Text);
    }

    [Fact]
    public void NoPinnedFiles_MessageUntouched()
    {
        var id = Spawn();

        _supervisor.Send(id, "Привет");

        Assert.Equal("Привет", Assert.Single(_supervisor.GetSession(id).Inbox).Text);
    }

    [Fact]
    public void RelativePin_ResolvesViaProjectRoot()
    {
        // Агентный пин (pin_file директора): относительный путь резолвится
        // от корня проекта (#123: per-agent WorkDir убрана, у проекта один корень).
        var owner = Spawn("worker", "Owner");
        var recipient = Spawn("worker", "Recipient");
        var workDir = Path.Combine(_root, "workdir");
        Directory.CreateDirectory(workDir);
        _projectWorkDir = workDir;
        _pinned.Pin(owner.Value, "report.md", "director");

        _supervisor.Send(recipient, "Задание");

        var text = Assert.Single(_supervisor.GetSession(recipient).Inbox).Text;
        Assert.Contains(
            "- " + Path.GetFullPath(Path.Combine(workDir, "report.md")),
            text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FirstMessage_DrainsToConversation_WithBlock()
    {
        // Блок доходит до МОДЕЛИ: слив inbox в разговор сохраняет его в
        // user-сообщении.
        var id = Spawn();
        _pinned.Pin(null, @"V:\docs\arch.md", "human");
        _llm.EnqueueText("Готово");

        _supervisor.Send(id, "Начинай");
        var outcome = await _supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        var user = _supervisor.GetSession(id).ConversationSnapshot()
            .First(m => m.Role == ChatRole.User);
        Assert.Contains("[Закреплённые файлы проекта", user.Content, StringComparison.Ordinal);
        Assert.Contains(@"- V:\docs\arch.md", user.Content, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}
