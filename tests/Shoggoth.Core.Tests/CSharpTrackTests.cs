using Shoggoth.Core.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// CSharpTrack (ROSLYN.md волна 3, порт QP CSharpSessionTrack): хранение
/// per-agent трека + дешёвый парсинг проектов из файла солюшена. Без
/// MSBuildWorkspace — чистый текст/JSON.
/// </summary>
public sealed class CSharpTrackTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_track_" + Guid.NewGuid().ToString("N")[..8]);

    private string TrackFile => Path.Combine(_root, CSharpTrack.FileName);

    public CSharpTrackTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Save_Load_RoundTrip()
    {
        CSharpTrack.Save(TrackFile, @"V:\projects\Game.sln", ["Game", "Game.Editor"]);

        var track = CSharpTrack.Load(TrackFile);

        Assert.NotNull(track);
        Assert.Equal(@"V:\projects\Game.sln", track!.ProjectFile);
        Assert.Equal(["Game", "Game.Editor"], track.Projects);
    }

    [Fact]
    public void Load_MissingFile_ReturnsNull()
    {
        Assert.Null(CSharpTrack.Load(TrackFile));
    }

    [Fact]
    public void Load_CorruptFile_ReturnsNull()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(TrackFile, "{ не json");

        Assert.Null(CSharpTrack.Load(TrackFile));
    }

    [Fact]
    public void Load_MissingProjectFile_ReturnsNull()
    {
        File.WriteAllText(TrackFile, """{"projects":["A"]}""");

        Assert.Null(CSharpTrack.Load(TrackFile));
    }

    [Fact]
    public void Clear_RemovesTrack()
    {
        CSharpTrack.Save(TrackFile, @"V:\Game.sln", ["Game"]);
        CSharpTrack.Clear(TrackFile);

        Assert.Null(CSharpTrack.Load(TrackFile));
        // Clear без файла — no-op (не бросает).
        CSharpTrack.Clear(TrackFile);
    }

    [Fact]
    public void ParseProjects_Slnx_NamesFromXml()
    {
        var slnx = Path.Combine(_root, "Mini.slnx");
        File.WriteAllText(slnx, """
        <Solution>
          <Project Path="src/A/A.csproj" Name="A" />
          <Folder Name="tests">
            <Project Path="tests/B.Tests/B.Tests.csproj" />
          </Folder>
        </Solution>
        """);

        Assert.Equal(["A", "B.Tests"], CSharpTrack.ParseProjects(slnx));
    }

    [Fact]
    public void ParseProjects_Sln_NamesFromText()
    {
        var sln = Path.Combine(_root, "Mini.sln");
        File.WriteAllText(sln, """
        Microsoft Visual Studio Solution File, Format Version 12.00
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "A", "src\A\A.csproj", "{GUID-1}"
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "B", "src\B\B.csproj", "{GUID-2}"
        Global
        EndGlobal
        """);

        Assert.Equal(["A", "B"], CSharpTrack.ParseProjects(sln));
    }

    [Fact]
    public void ParseProjects_Csproj_SingleName()
    {
        var csproj = Path.Combine(_root, "Game.Core.csproj");
        File.WriteAllText(csproj, "<Project />");

        Assert.Equal(["Game.Core"], CSharpTrack.ParseProjects(csproj));
    }

    [Fact]
    public void ParseProjects_UnknownExtension_Empty()
    {
        var txt = Path.Combine(_root, "readme.txt");
        File.WriteAllText(txt, "x");

        Assert.Empty(CSharpTrack.ParseProjects(txt));
    }

    [Fact]
    public void ParseProjects_CorruptFile_Empty()
    {
        var slnx = Path.Combine(_root, "broken.slnx");
        File.WriteAllText(slnx, "<Solution><Project");

        Assert.Empty(CSharpTrack.ParseProjects(slnx));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}