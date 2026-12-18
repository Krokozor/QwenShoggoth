using Shoggoth.Core.Agents;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Волна 3 (ROSLYN.md): внешние проекты/worktrees — per-agent трек
/// (roslyn_track/untrack/projects) и резолв цели (RoslynToolTarget):
/// трек выигрывает у home-преднастройки; без трека вне харнесса — честная
/// ошибка (без fallback на дом). Интеграционные: реальный MSBuildWorkspace на
/// временных солюшенах; кэш внешних инстансов чистится в Dispose.
/// </summary>
public sealed class RoslynTrackToolTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_roslyntrack_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string _agentDir;
    private readonly string _homeDir;
    private readonly RoslynService _home;
    private readonly RoslynToolTarget _target;

    // Трекнутые внешние файлы — для ForgetProjectFile в Dispose (иначе кэш
    // внешних инстансов протечёт между тестами процесса).
    private readonly List<string> _trackedFiles = [];

    private const string MiniCsproj = """
    <Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup>
        <TargetFramework>net10.0</TargetFramework>
      </PropertyGroup>
    </Project>
    """;

    public RoslynTrackToolTests()
    {
        Directory.CreateDirectory(_root);
        _agentDir = Path.Combine(_root, "agent");
        Directory.CreateDirectory(_agentDir);
        _homeDir = Path.Combine(_root, "home");
        Directory.CreateDirectory(_homeDir);
        File.WriteAllText(Path.Combine(_homeDir, "Home.csproj"), MiniCsproj);
        File.WriteAllText(Path.Combine(_homeDir, "HomeClass.cs"),
            "public class HomeClass { public int Value => 1; }");
        _home = new RoslynService(Path.Combine(_homeDir, "Home.csproj"));
        _target = new RoslynToolTarget(_home);
    }

    private ToolContext Context(string? workDir = null) => new()
    {
        AgentId = AgentId.New(),
        WorkDir = workDir,
        ResolveAgentPath = rel => Path.Combine(_agentDir, rel),
    };

    /// <summary>Внешний солюшен с одним классом ExtClass (отличим от домашнего).</summary>
    private string CreateExternalSolution(string name = "Ext")
    {
        var dir = Path.Combine(_root, name + "_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".csproj"), MiniCsproj);
        File.WriteAllText(Path.Combine(dir, name + "Class.cs"),
            $"public class {name}Class {{ public int Value => 42; }}");
        return dir;
    }

    private string TrackFile => Path.Combine(_agentDir, CSharpTrack.FileName);

    // ─────────────────────────── roslyn_track ───────────────────────────

    [Fact]
    public async Task Track_FolderWithSingleCsproj_SavesTrack_ToolsUseIt()
    {
        var ext = CreateExternalSolution();
        var tool = new RoslynTrackTool();

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = ext }), Context());

        Assert.Contains("Tracked", result);
        Assert.Contains("Ext.csproj", result);
        var track = CSharpTrack.Load(TrackFile);
        Assert.NotNull(track);
        Assert.Equal(Path.Combine(ext, "Ext.csproj"), track!.ProjectFile);
        _trackedFiles.Add(track.ProjectFile);

        // Тулзы видят ВНЕШНИЙ солюшен: ExtClass находится, домашний — нет.
        var symbol = new RoslynSymbolTool(_target);
        var found = await symbol.ExecuteAsync("""{"name":"ExtClass"}""", Context());
        Assert.Contains("ExtClass", found);
        var notFound = await symbol.ExecuteAsync("""{"name":"HomeClass"}""", Context());
        Assert.Contains("no symbol named 'HomeClass' found", notFound);
    }

    [Fact]
    public async Task Track_RelativePath_ResolvesFromWorkDir()
    {
        var ext = CreateExternalSolution("Rel");
        var tool = new RoslynTrackTool();

        var result = await tool.ExecuteAsync(
            """{"path":"Rel.csproj"}""", Context(ext));

        Assert.Contains("Tracked", result);
        var track = CSharpTrack.Load(TrackFile);
        Assert.NotNull(track);
        Assert.Equal(Path.Combine(ext, "Rel.csproj"), track!.ProjectFile);
        _trackedFiles.Add(track.ProjectFile);
    }

    [Fact]
    public async Task Track_MultipleCandidates_ListsThem_NoTrackSaved()
    {
        var ext = CreateExternalSolution("Multi");
        File.WriteAllText(Path.Combine(ext, "Second.csproj"), MiniCsproj);
        var tool = new RoslynTrackTool();

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = ext }), Context());

        Assert.Contains("multiple C# project files", result);
        Assert.Contains("Multi.csproj", result);
        Assert.Contains("Second.csproj", result);
        Assert.Null(CSharpTrack.Load(TrackFile)); // fail-fast: трек не сохранён
    }

    [Fact]
    public async Task Track_NoCandidates_Error()
    {
        var empty = Path.Combine(_root, "empty_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(empty);
        var tool = new RoslynTrackTool();

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = empty }), Context());

        Assert.Contains("no .slnx/.sln/.csproj found", result);
        Assert.Null(CSharpTrack.Load(TrackFile));
    }

    [Fact]
    public async Task Track_BrokenSolution_Error_NoTrackSaved()
    {
        // Битый .slnx → OpenSolutionAsync бросает (XmlException) → fail-fast:
        // трек не сохраняется. Для .csproj MSBuildWorkspace мягок (филантовый
        // проект с 0 документов вместо исключения) — это поведение наследуется
        // от Roslyn/QP, тулза его не меняет.
        var dir = Path.Combine(_root, "broken_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Broken.slnx"), "this is not a solution <<<");
        var tool = new RoslynTrackTool();

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = dir }), Context());

        Assert.Contains("failed to load", result);
        Assert.Null(CSharpTrack.Load(TrackFile)); // fail-fast: трек не сохранён
    }

    [Fact]
    public async Task Track_NoAgentContext_Error()
    {
        var ext = CreateExternalSolution("NoCtx");
        var tool = new RoslynTrackTool();
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = ext }; // без ResolveAgentPath

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = ext }), context);

        Assert.Contains("нет контекста агента", result);
    }

    // ─────────────────────────── roslyn_untrack ───────────────────────────

    [Fact]
    public async Task Untrack_ClearsTrack_ThenNothingToUntrack()
    {
        var ext = CreateExternalSolution("Un");
        var trackTool = new RoslynTrackTool();
        await trackTool.ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = ext }), Context());
        _trackedFiles.Add(Path.Combine(ext, "Un.csproj"));

        var untrack = new RoslynUntrackTool();
        var result = await untrack.ExecuteAsync("{}", Context());

        Assert.Contains("Untracked", result);
        Assert.Null(CSharpTrack.Load(TrackFile));
        var second = await untrack.ExecuteAsync("{}", Context());
        Assert.Contains("nothing to untrack", second);
    }

    // ─────────────────────────── roslyn_projects ───────────────────────────

    [Fact]
    public async Task Projects_ListsTrackedProjects()
    {
        var ext = CreateExternalSolution("Proj");
        await new RoslynTrackTool().ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = ext }), Context());
        _trackedFiles.Add(Path.Combine(ext, "Proj.csproj"));

        var result = await new RoslynProjectsTool(_target).ExecuteAsync("{}", Context());

        Assert.Contains("Tracked for this agent", result);
        Assert.Contains("Proj", result);
    }

    [Fact]
    public async Task Projects_NoTrack_HomeWorkDir_HomePresetMessage()
    {
        var result = await new RoslynProjectsTool(_target).ExecuteAsync("{}", Context(_homeDir));

        Assert.Contains("home preset", result);
    }

    [Fact]
    public async Task Projects_NoTrack_ExternalWorkDir_UseTrackMessage()
    {
        var result = await new RoslynProjectsTool(_target).ExecuteAsync("{}", Context(CreateExternalSolution("PT")));

        Assert.Contains("roslyn_track", result);
    }

    // ─────────────────────────── резолв цели ───────────────────────────

    [Fact]
    public async Task Track_WinsOverHome_EvenWhenWorkDirIsHarness()
    {
        // WorkDir — под корнем харнесса, но трек указывает на внешний солюшен:
        // выигрывает трек (осознанный выбор агента).
        var ext = CreateExternalSolution("Win");
        await new RoslynTrackTool().ExecuteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { path = ext }), Context(_homeDir));
        _trackedFiles.Add(Path.Combine(ext, "Win.csproj"));

        var found = await new RoslynSymbolTool(_target)
            .ExecuteAsync("""{"name":"WinClass"}""", Context(_homeDir));
        Assert.Contains("WinClass", found);
    }

    [Fact]
    public async Task NoTrack_ExternalWorkDir_HonestError_NoHomeFallback()
    {
        // Трека нет, WorkDir вне харнесса — честная ошибка, а не тихий
        // fallback на домашний солюшен (урок QP: модель думает, что смотрит
        // чужой проект, а получает харнесс).
        var ext = CreateExternalSolution("Honest");

        var result = await new RoslynSymbolTool(_target)
            .ExecuteAsync("""{"name":"ExtClass"}""", Context(ext));

        Assert.Contains("roslyn_track", result);
        Assert.DoesNotContain("HomeClass", result);
    }

    [Fact]
    public async Task NoTrack_HomeWorkDir_UsesHomeSolution()
    {
        var found = await new RoslynSymbolTool(_target)
            .ExecuteAsync("""{"name":"HomeClass"}""", Context(_homeDir));
        Assert.Contains("HomeClass", found);
    }

    [Fact]
    public async Task Track_DeletedProjectFile_HonestError()
    {
        // Трек указывает на исчезнувший файл — честная ошибка с подсказкой.
        Directory.CreateDirectory(_agentDir);
        CSharpTrack.Save(TrackFile, Path.Combine(_root, "gone.csproj"), ["Gone"]);

        var result = await new RoslynSymbolTool(_target)
            .ExecuteAsync("""{"name":"Whatever"}""", Context());

        Assert.Contains("больше не существует", result);
        Assert.Contains("roslyn_track", result);
    }

    public void Dispose()
    {
        foreach (var file in _trackedFiles)
        {
            try { RoslynService.ForgetProjectFile(file); }
            catch { /* best effort */ }
        }
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}