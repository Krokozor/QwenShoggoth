using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Связка стейджинга load_image через супервайзер (TOOL_EXPANSION волна E, e2e):
/// прод-провайдер ToolContext.StageImage копирует байты в uploads/ И добавляет
/// ChatAttachment в StagedImages (контракт ToolContext.StageImage) — AgentLoop
/// инжектит их user-сообщением после батча tool-ответов.
///
/// Регресс (волна E): провайдер возвращал attachment, НЕ добавляя в список —
/// юнит-тесты цикла с фейковыми провайдерами (добавляют сами) были зелёные,
/// а в проде инжект не происходил никогда (StagedImages всегда пуст).
/// </summary>
public class LoadImageStagingTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_staging_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ScriptedLlmClient _llm = new();

    public LoadImageStagingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        // Файл журнала держит писатель открытым — уборка best-effort
        // (конвенция AgentSupervisorTests).
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }

    [Fact]
    public async Task LoadImageCall_ProviderFeedsStagedImages_TurnInjectsUserMessage()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => _llm);
        var tools = new InMemoryToolRegistry();
        var multimodal = new MultimodalOptions();
        LoadImageTools.RegisterAll(tools, multimodal, new ToolLimitsOptions());
        var supervisor = new AgentSupervisor(
            tools, events, kanban, slots,
            new FileAgentStore(store),
            multimodal: multimodal,
            defaultWorkDir: _root);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });

        // Реальный файл-картинка (тулза валидирует расширение/размер, не байты).
        var imagePath = Path.Combine(_root, "shot.png");
        File.WriteAllBytes(imagePath, [0x89, 0x50, 0x4E, 0x47]);

        var id = supervisor.Spawn("worker", "Worker-1");
        _llm.EnqueueToolCall(
            ToolNames.LoadImage,
            $$"""{"paths":["{{imagePath.Replace("\\", "/")}}"]}""");
        _llm.EnqueueText("Вижу картинку");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Null(outcome.Error);
        Assert.Equal("Вижу картинку", outcome.FinalText);

        // Инжект: user-сообщение с вложением ПОСЛЕ tool-ответа батча.
        var conversation = supervisor.GetSession(id).ConversationSnapshot();
        var injected = conversation.LastOrDefault(m => m.Role == ChatRole.User);
        Assert.NotNull(injected);
        Assert.Equal("runtime", injected!.From);
        var attachment = Assert.Single(injected.Attachments ?? []);
        Assert.Equal("image/png", attachment.Mime);
        Assert.Contains("uploads", attachment.Path);
        Assert.EndsWith("shot.png", attachment.Path);

        // Байты действительно скопированы в каталог загрузок агента
        // (имя файла — up_<timestamp>_<guid>_shot.png).
        var uploadsDir = Path.Combine(_root, "agents", id.Value, "uploads");
        Assert.True(Directory.Exists(uploadsDir));
        var uploaded = Assert.Single(Directory.EnumerateFiles(uploadsDir));
        Assert.Contains("shot.png", Path.GetFileName(uploaded));
    }
}
