using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Browser;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Browser;
using Shoggoth.Infrastructure.Browser;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Фейк IBrowserHub для юнит-тестов browser-тулз (BROWSER.md волна 1):
/// настраиваемые результаты операций, запись вызовов, гард-флаги.
/// </summary>
internal sealed class FakeBrowserHub : IBrowserHub
{
    public List<string> Calls { get; } = [];

    public Dictionary<AgentId, BrowserPageInfo> Pages { get; } = [];

    public Dictionary<AgentId, string> Texts { get; } = [];

    public Dictionary<AgentId, byte[]> Shots { get; } = [];

    public Dictionary<AgentId, BrowserWaitInfo> Waits { get; } = [];

    public Dictionary<AgentId, IReadOnlyList<BrowserFindMatch>> Finds { get; } = [];

    public Dictionary<AgentId, string> Evaluations { get; } = [];

    public Dictionary<AgentId, BrowserDownloadInfo> Downloads { get; } = [];

    public Dictionary<AgentId, IReadOnlyList<BrowserTabInfo>> Tabs { get; } = [];

    public Dictionary<AgentId, IReadOnlyList<BrowserLogEntry>> ConsoleLogs { get; } = [];

    public Dictionary<AgentId, IReadOnlyList<BrowserNetworkEntry>> NetworkLogs { get; } = [];

    public HashSet<AgentId> Guarded { get; } = [];

    public List<AgentId> Closed { get; } = [];

    /// <summary>Если задан — все операции возвращают ошибку с этим текстом.</summary>
    public string? FailWith { get; set; }

#pragma warning disable CS0067 // Событие не используется фейком — реализация интерфейса.
    public event Action<BrowserHubEvent>? Changed;
#pragma warning restore CS0067

    public Task<BrowserOutcome<BrowserPageInfo>> NavigateAsync(
        AgentId agentId, string? url, BrowserNavAction action,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"navigate:{action}:{url}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<BrowserPageInfo>.Success(
                Pages.GetValueOrDefault(agentId, new BrowserPageInfo("about:blank", ""))))
            : Task.FromResult(BrowserOutcome<BrowserPageInfo>.Failure(FailWith));
    }

    public Task<BrowserOutcome<BrowserPageInfo>> ClickAsync(
        AgentId agentId, string? selector, double? x, double? y,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"click:{selector ?? $"{x},{y}"}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<BrowserPageInfo>.Success(
                Pages.GetValueOrDefault(agentId, new BrowserPageInfo("about:blank", ""))))
            : Task.FromResult(BrowserOutcome<BrowserPageInfo>.Failure(FailWith));
    }

    public Task<BrowserOutcome<BrowserPageInfo>> TypeAsync(
        AgentId agentId, string selector, string text, bool submit,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"type:{selector}:{submit}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<BrowserPageInfo>.Success(
                Pages.GetValueOrDefault(agentId, new BrowserPageInfo("about:blank", ""))))
            : Task.FromResult(BrowserOutcome<BrowserPageInfo>.Failure(FailWith));
    }

    public Task<BrowserOutcome<BrowserWaitInfo>> WaitAsync(
        AgentId agentId, string? selector, string? text, bool appear, int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"wait:{selector ?? text}:{appear}:{timeoutMs}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<BrowserWaitInfo>.Success(
                Waits.GetValueOrDefault(agentId, new BrowserWaitInfo(false))))
            : Task.FromResult(BrowserOutcome<BrowserWaitInfo>.Failure(FailWith));
    }

    public Task<BrowserOutcome<byte[]>> ScreenshotAsync(
        AgentId agentId, bool fullPage, CancellationToken cancellationToken = default)
    {
        Calls.Add($"screenshot:{fullPage}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<byte[]>.Success(
                Shots.GetValueOrDefault(agentId, FakePng(800, 600))))
            : Task.FromResult(BrowserOutcome<byte[]>.Failure(FailWith));
    }

    public Task<BrowserOutcome<string>> ExtractTextAsync(
        AgentId agentId, CancellationToken cancellationToken = default)
    {
        Calls.Add("extract");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<string>.Success(
                Texts.GetValueOrDefault(agentId, string.Empty)))
            : Task.FromResult(BrowserOutcome<string>.Failure(FailWith));
    }

    public Task<BrowserOutcome<BrowserPageInfo>> KeyAsync(
        AgentId agentId, string combo, string? selector,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"key:{combo}:{selector}");
        return PageResult(agentId);
    }

    public Task<BrowserOutcome<BrowserPageInfo>> SelectAsync(
        AgentId agentId, string selector, string value,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"select:{selector}:{value}");
        return PageResult(agentId);
    }

    public Task<BrowserOutcome<BrowserPageInfo>> ScrollAsync(
        AgentId agentId, double deltaX, double deltaY,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"scroll:{deltaX}:{deltaY}");
        return PageResult(agentId);
    }

    public Task<BrowserOutcome<IReadOnlyList<BrowserFindMatch>>> FindAsync(
        AgentId agentId, string query, bool jump,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"find:{query}:{jump}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserFindMatch>>.Success(
                Finds.GetValueOrDefault(agentId, [])))
            : Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserFindMatch>>.Failure(FailWith));
    }

    public Task<BrowserOutcome<string>> EvaluateAsync(
        AgentId agentId, string script,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"evaluate:{script}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<string>.Success(
                Evaluations.GetValueOrDefault(agentId, string.Empty)))
            : Task.FromResult(BrowserOutcome<string>.Failure(FailWith));
    }

    public Task<BrowserOutcome<string>> FetchAsync(
        AgentId agentId, string url, string method,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"fetch:{method}:{url}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<string>.Success(
                Evaluations.GetValueOrDefault(agentId, "HTTP 200\n")))
            : Task.FromResult(BrowserOutcome<string>.Failure(FailWith));
    }

    public Task<BrowserOutcome<BrowserDownloadInfo>> DownloadAsync(
        AgentId agentId, int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"download:{timeoutMs}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<BrowserDownloadInfo>.Success(
                Downloads.GetValueOrDefault(
                    agentId,
                    new BrowserDownloadInfo("/tmp/download.bin", "download.bin", 42, "https://example.com/file"))))
            : Task.FromResult(BrowserOutcome<BrowserDownloadInfo>.Failure(FailWith));
    }

    public Task<BrowserOutcome<BrowserPageInfo>> UploadAsync(
        AgentId agentId, string selector, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"upload:{selector}:{paths.Count}");
        return PageResult(agentId);
    }

    public Task<BrowserOutcome<IReadOnlyList<BrowserTabInfo>>> TabsAsync(
        AgentId agentId, string action, int? index, string? url,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"tabs:{action}:{index}:{url}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserTabInfo>>.Success(
                Tabs.GetValueOrDefault(agentId, [])))
            : Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserTabInfo>>.Failure(FailWith));
    }

    public Task<BrowserOutcome<IReadOnlyList<BrowserLogEntry>>> ConsoleAsync(
        AgentId agentId, int limit,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"console:{limit}");
        return Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserLogEntry>>.Success(
            ConsoleLogs.GetValueOrDefault(agentId, [])));
    }

    public Task<BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>> NetworkAsync(
        AgentId agentId, int limit,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"network:{limit}");
        return Task.FromResult(BrowserOutcome<IReadOnlyList<BrowserNetworkEntry>>.Success(
            NetworkLogs.GetValueOrDefault(agentId, [])));
    }

    public bool HasPage(AgentId agentId) => Pages.ContainsKey(agentId);

    public Task<BrowserPageInfo?> EnsurePageAsync(
        AgentId agentId, CancellationToken cancellationToken = default)
    {
        Calls.Add($"ensure:{agentId}");
        Pages.TryAdd(agentId, new BrowserPageInfo("about:blank", ""));
        return Task.FromResult<BrowserPageInfo?>(Pages[agentId]);
    }

    public IReadOnlyCollection<AgentId> GetLiveAgents() => [.. Pages.Keys];

    public long DownloadsCaptured => 0;

    public Task<BrowserPageInfo?> GetPageInfoAsync(
        AgentId agentId, CancellationToken cancellationToken = default)
    {
        Calls.Add($"state:{agentId}");
        return Task.FromResult<BrowserPageInfo?>(
            Pages.GetValueOrDefault(agentId));
    }

    public Task<BrowserOutcome<byte[]>> ScreenshotFrameAsync(
        AgentId agentId, int quality,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"frame:{quality}");
        return FailWith is null
            ? Task.FromResult(BrowserOutcome<byte[]>.Success([1, 2, 3]))
            : Task.FromResult(BrowserOutcome<byte[]>.Failure(FailWith));
    }

    public Task SendMouseAsync(
        AgentId agentId, string action, double x, double y, string button,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"mouse:{action}:{button}");
        return Task.CompletedTask;
    }

    public Task SendKeyAsync(
        AgentId agentId, string action, string key,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"key-raw:{action}:{key}");
        return Task.CompletedTask;
    }

    public bool TryBeginTakeover(AgentId agentId)
    {
        Calls.Add($"takeover-begin:{agentId}");
        return Guarded.Add(agentId);
    }

    public void EndTakeover(AgentId agentId)
    {
        Calls.Add($"takeover-end:{agentId}");
        Guarded.Remove(agentId);
    }

    private Task<BrowserOutcome<BrowserPageInfo>> PageResult(AgentId agentId) =>
        FailWith is null
            ? Task.FromResult(BrowserOutcome<BrowserPageInfo>.Success(
                Pages.GetValueOrDefault(agentId, new BrowserPageInfo("about:blank", ""))))
            : Task.FromResult(BrowserOutcome<BrowserPageInfo>.Failure(FailWith));

    public Task ClosePageAsync(AgentId agentId)
    {
        Calls.Add($"close:{agentId.Value}");
        Closed.Add(agentId);
        return Task.CompletedTask;
    }

    public Task ClosePagesAsync(IEnumerable<AgentId> agentIds)
    {
        foreach (var id in agentIds.ToList())
        {
            Closed.Add(id);
        }

        return Task.CompletedTask;
    }

    public Task ShutdownAsync() => Task.CompletedTask;

    public bool IsGuarded(AgentId agentId) => Guarded.Contains(agentId);

    public void SetGuarded(AgentId agentId, bool guarded)
    {
        if (guarded)
        {
            Guarded.Add(agentId);
        }
        else
        {
            Guarded.Remove(agentId);
        }
    }

    /// <summary>Минимальный «PNG»: сигнатура + размеры в IHDR (тулз читает их для отчёта).</summary>
    public static byte[] FakePng(int width, int height)
    {
        var bytes = new byte[24];
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        WriteBigEndian(bytes, 16, width);
        WriteBigEndian(bytes, 20, height);
        return bytes;
    }

    private static void WriteBigEndian(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }
}

/// <summary>
/// Browser-тулзы (BROWSER.md волна 1): форматирование результатов, пагинация
/// extract, гард takeover'а, стейджинг скриншота, ошибки хаба.
/// </summary>
public class BrowserToolsTests
{
    private static ToolContext NewContext(
        AgentId agentId,
        List<string>? staged = null,
        bool withStaging = true)
    {
        var context = new ToolContext { AgentId = agentId };
        if (withStaging)
        {
            context.StageImage = path =>
            {
                staged?.Add(path);
                return new ChatAttachment { Path = path, Mime = "image/png", SizeBytes = 10 };
            };
        }

        return context;
    }

    // ── browser_navigate ─────────────────────────────────────────────────────

    [Fact]
    public async Task Navigate_Goto_ReturnsUrlAndTitle()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Pages[agent] = new BrowserPageInfo("https://example.com/page", "Example");
        var tool = new BrowserNavigateTool(hub);

        var result = await tool.ExecuteAsync(
            """{"url":"https://example.com/page"}""", NewContext(agent));

        Assert.Contains("url=https://example.com/page", result);
        Assert.Contains("title=Example", result);
        Assert.Contains("navigate:Goto:https://example.com/page", hub.Calls);
    }

    [Fact]
    public async Task Navigate_GotoWithoutUrl_Error()
    {
        var tool = new BrowserNavigateTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
        Assert.Contains("url", result);
    }

    [Fact]
    public async Task Navigate_UnknownAction_Error()
    {
        var tool = new BrowserNavigateTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{"action":"jump","url":"https://example.com"}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
        Assert.Contains("jump", result);
    }

    [Fact]
    public async Task Navigate_Guarded_RejectedWithoutHubCall()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);
        var tool = new BrowserNavigateTool(hub);

        var result = await tool.ExecuteAsync(
            """{"url":"https://example.com"}""", NewContext(agent));

        Assert.DoesNotContain("Error:", result);
        Assert.Contains("под управлением владельца", result);
        Assert.Contains("угадывать", result);
        Assert.Empty(hub.Calls);
    }

    [Fact]
    public async Task Navigate_HubFailure_ErrorText()
    {
        var hub = new FakeBrowserHub { FailWith = "браузер упал" };
        var tool = new BrowserNavigateTool(hub);

        var result = await tool.ExecuteAsync(
            """{"url":"https://example.com"}""", NewContext(AgentId.New()));

        Assert.Equal("Error: браузер упал", result);
    }

    // ── browser_screenshot ───────────────────────────────────────────────────

    [Fact]
    public async Task Screenshot_StagesImageAndReportsSize()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Shots[agent] = FakeBrowserHub.FakePng(1280, 720);
        var staged = new List<string>();
        var tool = new BrowserScreenshotTool(hub);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent, staged));

        Assert.Contains("1280x720", result);
        Assert.Contains("приложен", result);
        var path = Assert.Single(staged);
        Assert.EndsWith(".png", path);
        Assert.True(File.Exists(path) is false, "временный файл после стейджинга удалён");
    }

    [Fact]
    public async Task Screenshot_WithoutStaging_Error()
    {
        var tool = new BrowserScreenshotTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{}""", NewContext(AgentId.New(), withStaging: false));

        Assert.StartsWith("Error:", result);
        Assert.Contains("стейджинг", result);
    }

    [Fact]
    public async Task Screenshot_Guarded_StillWorks()
    {
        // Read-only тулзы работают во время takeover'а (BROWSER.md §6):
        // агент «наблюдает», пока владелец водит браузер.
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);
        var staged = new List<string>();
        var tool = new BrowserScreenshotTool(hub);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent, staged));

        Assert.Contains("приложен", result);
        Assert.Single(staged);
    }

    // ── browser_extract ──────────────────────────────────────────────────────

    [Fact]
    public async Task Extract_DefaultPagination()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Texts[agent] = string.Join('\n', Enumerable.Range(1, 350).Select(i => $"line {i}"));
        var tool = new BrowserExtractTool(hub);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent));

        Assert.Contains("Строки 1–100 из 350", result);
        Assert.Contains("line 1", result);
        Assert.DoesNotContain("line 101", result);
        Assert.Contains("(продолжение: offset=100)", result);
        Assert.Contains("<web-content>", result);
        Assert.Contains("</web-content>", result);
    }

    [Fact]
    public async Task Extract_OffsetAndLimit()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Texts[agent] = string.Join('\n', Enumerable.Range(1, 350).Select(i => $"line {i}"));
        var tool = new BrowserExtractTool(hub);

        var result = await tool.ExecuteAsync(
            """{"offset":100,"limit":50}""", NewContext(agent));

        Assert.Contains("Строки 101–150 из 350", result);
        Assert.Contains("line 101", result);
        Assert.Contains("line 150", result);
        Assert.DoesNotContain("line 151", result);
    }

    [Fact]
    public async Task Extract_LimitCappedAt500()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Texts[agent] = string.Join('\n', Enumerable.Range(1, 600).Select(i => $"line {i}"));
        var tool = new BrowserExtractTool(hub);

        var result = await tool.ExecuteAsync(
            """{"limit":1000}""", NewContext(agent));

        Assert.Contains("Строки 1–500 из 600", result);
        Assert.Contains("(продолжение: offset=500)", result);
    }

    [Fact]
    public async Task Extract_DefaultLinesFromSettings()
    {
        // Дефолт пагинации — из настроек (config/tools.json → Browser.Extract*).
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Texts[agent] = string.Join('\n', Enumerable.Range(1, 350).Select(i => $"line {i}"));
        var limits = new ToolLimitsOptions { Browser = { ExtractDefaultLines = 20 } };
        var tool = new BrowserExtractTool(hub, limits);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent));

        Assert.Contains("Строки 1–20 из 350", result);
        Assert.DoesNotContain("line 21", result);
        Assert.Contains("(продолжение: offset=20)", result);
    }

    [Fact]
    public async Task Extract_MaxLinesMinusOne_NoCap()
    {
        // Потолок -1 = без потолка: limit модели проходит целиком.
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Texts[agent] = string.Join('\n', Enumerable.Range(1, 600).Select(i => $"line {i}"));
        var limits = new ToolLimitsOptions { Browser = { ExtractMaxLines = -1 } };
        var tool = new BrowserExtractTool(hub, limits);

        var result = await tool.ExecuteAsync(
            """{"limit":1000}""", NewContext(agent));

        Assert.Contains("Строки 1–600 из 600", result);
    }

    [Fact]
    public async Task Extract_DefaultLinesMinusOne_AllLines()
    {
        // Дефолт -1 = все строки до конца страницы (как read_file).
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Texts[agent] = string.Join('\n', Enumerable.Range(1, 350).Select(i => $"line {i}"));
        var limits = new ToolLimitsOptions { Browser = { ExtractDefaultLines = -1 } };
        var tool = new BrowserExtractTool(hub, limits);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent));

        Assert.Contains("Строки 1–350 из 350", result);
    }

    [Fact]
    public async Task Extract_EmptyPage()
    {
        var tool = new BrowserExtractTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.Contains("Страница пуста", result);
    }

    // ── browser_click / browser_type / browser_wait ─────────────────────────

    [Fact]
    public async Task Click_WithoutSelectorAndCoords_Error()
    {
        var tool = new BrowserClickTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
        Assert.Contains("selector", result);
    }

    [Fact]
    public async Task Click_BySelector_CallsHub()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Pages[agent] = new BrowserPageInfo("https://example.com/next", "Next");
        var tool = new BrowserClickTool(hub);

        var result = await tool.ExecuteAsync(
            """{"selector":"button.submit"}""", NewContext(agent));

        Assert.Contains("url=https://example.com/next", result);
        Assert.Contains("click:button.submit", hub.Calls);
    }

    [Fact]
    public async Task Click_Guarded_Rejected()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);
        var tool = new BrowserClickTool(hub);

        var result = await tool.ExecuteAsync(
            """{"selector":"button.submit"}""", NewContext(agent));

        Assert.Contains("под управлением владельца", result);
        Assert.Empty(hub.Calls);
    }

    [Fact]
    public async Task Type_WithoutSelector_Error()
    {
        var tool = new BrowserTypeTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{"text":"привет"}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Type_PassesSelectorTextAndSubmit()
    {
        var hub = new FakeBrowserHub();
        var tool = new BrowserTypeTool(hub);

        await tool.ExecuteAsync(
            """{"selector":"input[name=q]","text":"котики","submit":true}""",
            NewContext(AgentId.New()));

        Assert.Contains("type:input[name=q]:True", hub.Calls);
    }

    [Fact]
    public async Task Wait_WithoutCondition_Error()
    {
        var tool = new BrowserWaitTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Wait_TimedOut_IsResultNotError()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Waits[agent] = new BrowserWaitInfo(true);
        var tool = new BrowserWaitTool(hub);

        var result = await tool.ExecuteAsync(
            """{"selector":"#done"}""", NewContext(agent));

        Assert.DoesNotContain("Error:", result);
        Assert.Contains("Таймаут", result);
    }

    [Fact]
    public async Task Wait_ConditionMet()
    {
        var tool = new BrowserWaitTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{"text":"Готово"}""", NewContext(AgentId.New()));

        Assert.Contains("Условие выполнено", result);
    }

    [Fact]
    public async Task Wait_TimeoutsFromSettings()
    {
        // Дефолт и потолок ожидания — из настроек (config/tools.json →
        // Browser.Wait*): FakeBrowserHub пишет фактический timeout_ms в Calls.
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        var limits = new ToolLimitsOptions
        {
            Browser = { WaitDefaultTimeoutMs = 7777, WaitMaxTimeoutMs = -1 },
        };
        var tool = new BrowserWaitTool(hub, limits);

        // timeout_ms не передан — дефолт из настроек.
        await tool.ExecuteAsync("""{"selector":"#x"}""", NewContext(agent));
        Assert.Contains("wait:#x:True:7777", hub.Calls);

        // Потолок -1: модель может запросить таймаут больше дефолтного клампа.
        await tool.ExecuteAsync(
            """{"selector":"#y","timeout_ms":500000}""", NewContext(agent));
        Assert.Contains("wait:#y:True:500000", hub.Calls);
    }

    [Fact]
    public async Task Wait_DefaultTimeoutFromSettings_UsedWhenZero()
    {
        // Явный timeout_ms=0 — «не передан»: клампится к дефолту из настроек.
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        var limits = new ToolLimitsOptions { Browser = { WaitDefaultTimeoutMs = 4321 } };
        var tool = new BrowserWaitTool(hub, limits);

        await tool.ExecuteAsync(
            """{"text":"ok","timeout_ms":0}""", NewContext(agent));

        Assert.Contains("wait:ok:True:4321", hub.Calls);
    }

    [Fact]
    public async Task Wait_MinAboveMax_DoesNotThrow_ClampsToMax()
    {
        // min > max (ручная правка мимо Sanitize/UI): тулза не падает —
        // кламп складывается к потолку (Math.Min(min, max) как нижняя
        // граница; потолок — страховка — сохраняется).
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        var limits = new ToolLimitsOptions
        {
            Browser = { WaitMinTimeoutMs = 5000, WaitMaxTimeoutMs = 1000 },
        };
        var tool = new BrowserWaitTool(hub, limits);

        await tool.ExecuteAsync("""{"selector":"#x"}""", NewContext(agent));

        Assert.Contains("wait:#x:True:1000", hub.Calls);
    }

    // ── Волна 2: key/select/scroll ──────────────────────────────────────────

    [Fact]
    public async Task Key_WithoutCombo_Error()
    {
        // Отсутствующий required-параметр ловит ToolBinding.Bind (исключение →
        // «Error: missing required parameter» в реестре); ручная проверка —
        // пустое значение. Здесь тестируем ручной слой.
        var tool = new BrowserKeyTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{"combo":""}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Key_PassesComboAndSelector()
    {
        var hub = new FakeBrowserHub();
        var tool = new BrowserKeyTool(hub);

        await tool.ExecuteAsync(
            """{"combo":"Control+a","selector":"#field"}""", NewContext(AgentId.New()));

        Assert.Contains("key:Control+a:#field", hub.Calls);
    }

    [Fact]
    public async Task Key_Guarded_Rejected()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);
        var tool = new BrowserKeyTool(hub);

        var result = await tool.ExecuteAsync("""{"combo":"Enter"}""", NewContext(agent));

        Assert.Contains("под управлением владельца", result);
        Assert.Empty(hub.Calls);
    }

    [Fact]
    public async Task Select_WithoutSelector_Error()
    {
        var tool = new BrowserSelectTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{"selector":"","value":"x"}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Scroll_DefaultsAndCall()
    {
        var hub = new FakeBrowserHub();
        var tool = new BrowserScrollTool(hub);

        await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.Contains("scroll:0:600", hub.Calls);
    }

    // ── Волна 2: find ───────────────────────────────────────────────────────

    [Fact]
    public async Task Find_WithoutQuery_Error()
    {
        var tool = new BrowserFindTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{"query":""}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Find_Matches_Formatted()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Finds[agent] =
        [
            new BrowserFindMatch(0, "кот в перчатках", 1234, true),
            new BrowserFindMatch(1, "перчаткин кот", 5678, false),
        ];
        var tool = new BrowserFindTool(hub);

        var result = await tool.ExecuteAsync("""{"query":"кот"}""", NewContext(agent));

        Assert.Contains("Найдено совпадений: 2", result);
        Assert.Contains("y=1234", result);
        Assert.Contains("видимо", result);
        Assert.Contains("вне экрана", result);
    }

    [Fact]
    public async Task Find_NoMatches()
    {
        var tool = new BrowserFindTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{"query":"ёжик"}""", NewContext(AgentId.New()));

        Assert.Contains("не найдено", result);
    }

    [Fact]
    public async Task Find_Guarded_StillWorks()
    {
        // Наблюдение (find) работает во время takeover'а — как screenshot/extract.
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);
        var tool = new BrowserFindTool(hub);

        var result = await tool.ExecuteAsync("""{"query":"кот"}""", NewContext(agent));

        Assert.Contains("не найдено", result);
    }

    // ── Волна 2: evaluate/fetch ─────────────────────────────────────────────

    [Fact]
    public async Task Evaluate_WithoutScript_Error()
    {
        var tool = new BrowserEvaluateTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{"script":""}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Evaluate_PassesResultThrough()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Evaluations[agent] = "42";
        var tool = new BrowserEvaluateTool(hub);

        var result = await tool.ExecuteAsync(
            """{"script":"() => 6*7"}""", NewContext(agent));

        Assert.Equal("42", result);
        Assert.Contains("evaluate:() => 6*7", hub.Calls);
    }

    [Fact]
    public async Task Evaluate_Guarded_Rejected()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);
        var tool = new BrowserEvaluateTool(hub);

        var result = await tool.ExecuteAsync(
            """{"script":"1+1"}""", NewContext(agent));

        Assert.Contains("под управлением владельца", result);
    }

    [Fact]
    public async Task Fetch_WithoutUrl_Error()
    {
        var tool = new BrowserFetchTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{"url":""}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Fetch_ReturnsHubText()
    {
        var hub = new FakeBrowserHub();
        var tool = new BrowserFetchTool(hub);

        var result = await tool.ExecuteAsync(
            """{"url":"https://api.example.com/data","method":"POST"}""",
            NewContext(AgentId.New()));

        Assert.Contains("HTTP 200", result);
        Assert.Contains("fetch:POST:https://api.example.com/data", hub.Calls);
    }

    // ── Волна 2: download ───────────────────────────────────────────────────

    [Fact]
    public async Task Download_FormatsResult()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Downloads[agent] = new BrowserDownloadInfo(
            @"C:\data\agents\a1\downloads\отчёт.pdf", "отчёт.pdf", 12345, "https://example.com/report.pdf");
        var tool = new BrowserDownloadTool(hub);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent));

        Assert.Contains("отчёт.pdf", result);
        Assert.Contains("12345 байт", result);
        Assert.Contains("C:\\data\\agents\\a1\\downloads\\отчёт.pdf", result);
    }

    [Fact]
    public async Task Download_NoDownloads_Error()
    {
        var hub = new FakeBrowserHub { FailWith = "нет загрузок за 10000 мс" };
        var tool = new BrowserDownloadTool(hub);

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
        Assert.Contains("нет загрузок", result);
    }

    // ── Волна 2: upload ─────────────────────────────────────────────────────

    [Fact]
    public async Task Upload_WithoutSelector_Error()
    {
        var tool = new BrowserUploadTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{"selector":"","paths":["a.txt"]}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Upload_MissingFile_Reported()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_upload_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var hub = new FakeBrowserHub();
            var tool = new BrowserUploadTool(hub);
            var context = new ToolContext { AgentId = AgentId.New(), WorkDir = root };

            var result = await tool.ExecuteAsync(
                """{"selector":"input[type=file]","paths":["нет-такого.txt"]}""", context);

            Assert.StartsWith("Error:", result);
            Assert.Contains("нет-такого.txt", result);
            Assert.Empty(hub.Calls);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Upload_ExistingFile_CallsHub()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_upload_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "doc.txt"), " contents ");
            var hub = new FakeBrowserHub();
            var tool = new BrowserUploadTool(hub);
            var context = new ToolContext { AgentId = AgentId.New(), WorkDir = root };

            var result = await tool.ExecuteAsync(
                """{"selector":"input[type=file]","paths":["doc.txt"]}""", context);

            Assert.Contains("upload:input[type=file]:1", hub.Calls);
            Assert.DoesNotContain("Error:", result);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ── Волна 2: tabs ───────────────────────────────────────────────────────

    [Fact]
    public async Task Tabs_UnknownAction_Error()
    {
        var tool = new BrowserTabsTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync(
            """{"action":"explode"}""", NewContext(AgentId.New()));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task Tabs_List_Formatted()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Tabs[agent] =
        [
            new BrowserTabInfo(0, "https://example.com", "Example", true),
            new BrowserTabInfo(1, "https://example.org", "", false),
        ];
        var tool = new BrowserTabsTool(hub);

        var result = await tool.ExecuteAsync("""{"action":"list"}""", NewContext(agent));

        Assert.Contains("Вкладки (2):", result);
        Assert.Contains("[0]* https://example.com — Example", result);
        Assert.Contains("[1]  https://example.org", result);
    }

    [Fact]
    public async Task Tabs_Empty()
    {
        var tool = new BrowserTabsTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{"action":"list"}""", NewContext(AgentId.New()));

        Assert.Contains("Вкладок нет", result);
    }

    [Fact]
    public async Task Tabs_Close_Guarded_Rejected_ListAllowed()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.Guarded.Add(agent);

        var close = new BrowserTabsTool(hub);
        var closeResult = await close.ExecuteAsync(
            """{"action":"close","index":0}""", NewContext(agent));
        Assert.Contains("под управлением владельца", closeResult);

        var list = new BrowserTabsTool(hub);
        var listResult = await list.ExecuteAsync("""{"action":"list"}""", NewContext(agent));
        Assert.Contains("Вкладок нет", listResult);
        Assert.DoesNotContain("tabs:close", string.Join(";", hub.Calls));
    }

    // ── Волна 2: console/network ────────────────────────────────────────────

    [Fact]
    public async Task Console_Empty()
    {
        var tool = new BrowserConsoleTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.Contains("Консоль пуста", result);
    }

    [Fact]
    public async Task Console_FormatsEntries()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.ConsoleLogs[agent] =
        [
            new BrowserLogEntry("error", "Uncaught TypeError", "page.js:10"),
            new BrowserLogEntry("log", "hello", null),
        ];
        var tool = new BrowserConsoleTool(hub);

        var result = await tool.ExecuteAsync("""{"limit":10}""", NewContext(agent));

        Assert.Contains("[error] Uncaught TypeError (page.js:10)", result);
        Assert.Contains("[log] hello", result);
    }

    [Fact]
    public async Task Network_Empty()
    {
        var tool = new BrowserNetworkTool(new FakeBrowserHub());

        var result = await tool.ExecuteAsync("""{}""", NewContext(AgentId.New()));

        Assert.Contains("Сетевой лог пуст", result);
    }

    [Fact]
    public async Task Network_FormatsEntries()
    {
        var hub = new FakeBrowserHub();
        var agent = AgentId.New();
        hub.NetworkLogs[agent] =
        [
            new BrowserNetworkEntry("GET", 200, "https://example.com/"),
            new BrowserNetworkEntry("POST", 404, "https://example.com/api"),
        ];
        var tool = new BrowserNetworkTool(hub);

        var result = await tool.ExecuteAsync("""{}""", NewContext(agent));

        Assert.Contains("GET 200 https://example.com/", result);
        Assert.Contains("POST 404 https://example.com/api", result);
    }

    // ── Полка (TOOL_SHELVES волна 2): все browser-тулзы в группе Browser ────

    [Fact]
    public void AllBrowserTools_DeclareBrowserShelf()
    {
        var registry = new InMemoryToolRegistry();
        BrowserTools.RegisterAll(registry, new FakeBrowserHub(), new ToolLimitsOptions());

        var definitions = registry.Definitions;
        Assert.Equal(17, definitions.Count);
        Assert.All(definitions, definition =>
        {
            Assert.Equal(ToolGroup.Browser, definition.Group);
            Assert.StartsWith("browser_", definition.Name);
        });
    }

    [Fact]
    public void BrowserTools_NamesMatchToolNames()
    {
        var registry = new InMemoryToolRegistry();
        BrowserTools.RegisterAll(registry, new FakeBrowserHub(), new ToolLimitsOptions());

        Assert.Equal(
            [
                ToolNames.BrowserNavigate,
                ToolNames.BrowserScreenshot,
                ToolNames.BrowserExtract,
                ToolNames.BrowserClick,
                ToolNames.BrowserType,
                ToolNames.BrowserWait,
                ToolNames.BrowserKey,
                ToolNames.BrowserSelect,
                ToolNames.BrowserScroll,
                ToolNames.BrowserFind,
                ToolNames.BrowserEvaluate,
                ToolNames.BrowserFetch,
                ToolNames.BrowserDownload,
                ToolNames.BrowserUpload,
                ToolNames.BrowserTabs,
                ToolNames.BrowserConsole,
                ToolNames.BrowserNetwork,
            ],
            registry.Definitions.Select(definition => definition.Name));
    }
}

/// <summary>
/// Хук BROWSER.md §4.3: kill агента закрывает его вкладку браузера.
/// </summary>
public class BrowserKillHookTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_browserkill_" + Guid.NewGuid().ToString("N")[..8]);

    public BrowserKillHookTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task Kill_Agent_ClosesBrowserPage()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var hub = new FakeBrowserHub();
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots, browserHub: hub);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });

        var id = supervisor.Spawn("worker", "Worker-1");
        Assert.True(await supervisor.Kill(id));

        Assert.Contains(id, hub.Closed);
    }

    [Fact]
    public async Task Kill_Agent_WithoutHub_Works()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });

        var id = supervisor.Spawn("worker", "Worker-1");

        Assert.True(await supervisor.Kill(id));
    }

    [Fact]
    public async Task Kill_RaisesAgentKilled()
    {
        // Событие для пост-уборки, привязанной к личности агента (архивация
        // скачиваний, BROWSER.md §4.4 — wiring в Program.cs).
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" }],
            _ => new ScriptedLlmClient());
        var supervisor = new AgentSupervisor(
            new InMemoryToolRegistry(), events, kanban, slots);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });

        AgentId? killed = null;
        supervisor.AgentKilled += id => killed = id;

        var id = supervisor.Spawn("worker", "Worker-1");
        Assert.True(await supervisor.Kill(id));

        Assert.Equal(id, killed);
    }
}

/// <summary>
/// Takeover-семантика хаба (BROWSER.md §6): один владелец на вкладку,
/// гард ставится/снимается. Юнит-уровень — браузер НЕ поднимается (ленивый
/// старт: конструктор и эти операции не трогают Playwright).
/// </summary>
public class BrowserHubTakeoverTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_hub_" + Guid.NewGuid().ToString("N")[..8]);

    public BrowserHubTakeoverTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private PlaywrightBrowserHub NewHub() =>
        new(new BrowserConfig { PageIdleTimeoutMinutes = 0 }, _root);

    [Fact]
    public void Takeover_SingleOwner_PerAgent()
    {
        var hub = NewHub();
        var a = AgentId.New();
        var b = AgentId.New();

        Assert.True(hub.TryBeginTakeover(a));
        Assert.False(hub.TryBeginTakeover(a), "второй владелец отклоняется");
        Assert.True(hub.IsGuarded(a));
        Assert.False(hub.IsGuarded(b), "гард per-вкладку");

        hub.EndTakeover(a);
        Assert.False(hub.IsGuarded(a));
        Assert.True(hub.TryBeginTakeover(a), "повторный захват после освобождения");

        hub.EndTakeover(a);
    }

    [Fact]
    public async Task EndTakeover_Idempotent()
    {
        var hub = NewHub();
        var a = AgentId.New();

        hub.EndTakeover(a); // ничего не захвачено — не бросает
        hub.TryBeginTakeover(a);
        hub.EndTakeover(a);
        hub.EndTakeover(a);

        Assert.False(hub.IsGuarded(a));
        await hub.ShutdownAsync();
    }

    [Fact]
    public async Task NoBrowser_HasPageFalse_InfoNull_CloseNoOp()
    {
        var hub = NewHub();
        var a = AgentId.New();

        Assert.False(hub.HasPage(a));
        Assert.Null(await hub.GetPageInfoAsync(a));
        await hub.ClosePageAsync(a); // без браузера — no-op, не бросает
        await hub.ShutdownAsync();
    }

    [Fact]
    public async Task NoBrowser_LiveAgentsEmpty_DownloadsZero()
    {
        var hub = NewHub();

        Assert.Empty(hub.GetLiveAgents());
        Assert.Equal(0, hub.DownloadsCaptured);

        await hub.ShutdownAsync();
    }
}