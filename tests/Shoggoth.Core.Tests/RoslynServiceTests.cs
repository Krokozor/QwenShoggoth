using Shoggoth.Core.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// RoslynService (ROSLYN.md волна 1): ленивая загрузка, FindDocument, инвалидация
/// при изменении .cs. Минимальный временный проект (SDK-style csproj) — MSBuildWorkspace
/// эвалуирует его как есть, без внешних зависимостей.
/// </summary>
public sealed class RoslynServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_roslyn_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string _csproj;
    private readonly string _sourceFile;

    public RoslynServiceTests()
    {
        Directory.CreateDirectory(_root);
        _csproj = Path.Combine(_root, "Mini.csproj");
        File.WriteAllText(_csproj, """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """);
        _sourceFile = Path.Combine(_root, "Class1.cs");
        File.WriteAllText(_sourceFile, "public class Class1 { public int Value => 1; }");
    }

    [Fact]
    public async Task GetSolution_LoadsProject_Lazily()
    {
        var service = new RoslynService(_csproj);
        var solution = await service.GetSolutionAsync(CancellationToken.None);

        Assert.NotNull(solution);
        Assert.Single(solution.Projects);
    }

    [Fact]
    public async Task FindDocument_LocatesSourceFile()
    {
        var service = new RoslynService(_csproj);
        var solution = await service.GetSolutionAsync(CancellationToken.None);

        var doc = RoslynService.FindDocument(solution, _sourceFile);
        Assert.NotNull(doc);
    }

    [Fact]
    public async Task SourceEdit_IsPickedUpByNextGetSolution()
    {
        var service = new RoslynService(_csproj);
        await service.GetSolutionAsync(CancellationToken.None); // прогреть

        // Правка + явный сдвиг mtime в будущее (SourcesChangedSince сравнивает по mtime;
        // разрешение DateTime.Now ~15 мс, без сдвига правка могла «попасть» в тот же тик).
        File.WriteAllText(_sourceFile, "public class Class1 { public int Value => 42; }");
        File.SetLastWriteTime(_sourceFile, DateTime.Now.AddSeconds(5));

        var solution = await service.GetSolutionAsync(CancellationToken.None);
        var doc = RoslynService.FindDocument(solution, _sourceFile);
        Assert.NotNull(doc);
        var text = (await doc!.GetTextAsync()).ToString();
        Assert.Contains("42", text);
    }

    [Fact]
    public void ContainsSourceFile_CsprojInstance_ProjectDirectory()
    {
        // Однопроектный инстанс: скоуп = директория csproj. Проверка с диска —
        // без загрузки workspace (ленивая загрузка, ROSLYN.md «Скоуп»).
        var service = new RoslynService(_csproj);

        Assert.True(service.ContainsSourceFile(_sourceFile));
        Assert.False(service.ContainsSourceFile(
            Path.Combine(Path.GetTempPath(), "shoggoth_nope_" + Guid.NewGuid().ToString("N")[..8], "X.cs")));
    }

    [Fact]
    public void ContainsSourceFile_SolutionInstance_ProjectDirsFromSlnx()
    {
        // Инстанс на .slnx: скоуп = директории проектов из файла на диске
        // (пути нормализуются в абсолютные — иначе сравнение отпечатков и
        // скоуп-проверка врут).
        var projDir = Path.Combine(_root, "sub");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "Sub.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """);
        var slnx = Path.Combine(_root, "Mini.slnx");
        File.WriteAllText(slnx, """
        <Solution>
          <Project Path="sub/Sub.csproj" />
        </Solution>
        """);
        var service = new RoslynService(slnx);

        Assert.True(service.ContainsSourceFile(Path.Combine(projDir, "X.cs")));
        Assert.False(service.ContainsSourceFile(_sourceFile)); // _root\Class1.cs вне sub\
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}
