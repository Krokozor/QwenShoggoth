using Shoggoth.Core.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// RoslynDiagnostics (ROSLYN.md волна 1): сбор ошибок по солюшену, жёсткий таймаут
/// (пропуск), проброс отмены, best-effort при поломке. Минимальные временные проекты —
/// MSBuildWorkspace эвалуирует их как есть.
/// </summary>
public sealed class RoslynDiagnosticsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_roslyndiag_" + Guid.NewGuid().ToString("N")[..8]);

    public RoslynDiagnosticsTests() => Directory.CreateDirectory(_root);

    private string CreateProject(string source)
    {
        var dir = Path.Combine(_root, "proj" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Mini.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(dir, "Class1.cs"), source);
        return Path.Combine(dir, "Mini.csproj");
    }

    [Fact]
    public async Task CleanProject_ReturnsNull()
    {
        var csproj = CreateProject("public class Class1 { public int Value => 1; }");
        var service = new RoslynService(csproj);

        var result = await RoslynDiagnostics.CollectErrorsAsync(service, 60, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task BrokenProject_ReturnsFormattedErrors()
    {
        var csproj = CreateProject("public class Class1 { public int Value => Undefined.Method(); }");
        var service = new RoslynService(csproj);

        var result = await RoslynDiagnostics.CollectErrorsAsync(service, 60, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("CS0103", result);
        Assert.Contains("Class1.cs", result.Replace('\\', '/'));
    }

    [Fact]
    public async Task Timeout_SkipsDiagnostics()
    {
        var csproj = CreateProject("public class Class1 { public int Value => 1; }");
        var service = new RoslynService(csproj);

        // Нулевой таймаут: загрузка солюшена точно не укладывается — WaitAsync бросает
        // TimeoutException, хелпер возвращает null (батч завершается штатно).
        var result = await RoslynDiagnostics.CollectErrorsAsync(service, 0, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task CancelledToken_Propagates()
    {
        var csproj = CreateProject("public class Class1 { public int Value => 1; }");
        var service = new RoslynService(csproj);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // TaskCanceledException — подкласс OperationCanceledException; ThrowsAny
        // (не Throws: тот требует точного типа).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RoslynDiagnostics.CollectErrorsAsync(service, 60, cts.Token));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}
