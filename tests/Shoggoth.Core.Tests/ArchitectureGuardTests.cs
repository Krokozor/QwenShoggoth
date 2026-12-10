using System.Text.RegularExpressions;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Guard-тесты слоёв (техника QwenPlayground, DESIGN.md §16.17): структурные
/// границы держатся текстовым анализом csproj/исходников, а не только договорённостями.
/// Дёшево и ловит «помощные» регрессы.
/// </summary>
public class ArchitectureGuardTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !dir.EnumerateFiles("*.slnx").Any()
               && !dir.EnumerateFiles("*.sln").Any())
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ReadProjectFile(string project)
    {
        var path = Path.Combine(RepoRoot(), "src", project, project + ".csproj");
        Assert.True(File.Exists(path), $"Файл проекта не найден: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Core_Tfm_IsNotWindows()
    {
        var csproj = ReadProjectFile("Shoggoth.Core");
        var match = Regex.Match(csproj, "<TargetFramework>([^<]+)</TargetFramework>");
        Assert.True(match.Success, "В csproj Core нет <TargetFramework>");
        Assert.DoesNotContain("windows", match.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Core_HasNoProjectReferences()
    {
        // Домен не зависит от infra/UI — только от BCL (DESIGN.md §3.2).
        var csproj = ReadProjectFile("Shoggoth.Core");
        Assert.DoesNotContain("ProjectReference", csproj);
    }

    [Fact]
    public void Core_HasNoWebOrUiPackages()
    {
        var csproj = ReadProjectFile("Shoggoth.Core");
        Assert.DoesNotContain("Microsoft.AspNetCore", csproj);
        Assert.DoesNotContain("UseWPF", csproj);
        Assert.DoesNotContain("UseWindowsForms", csproj);
    }

    [Fact]
    public void Infrastructure_HasNoWebOrUiPackages()
    {
        var csproj = ReadProjectFile("Shoggoth.Infrastructure");
        Assert.DoesNotContain("Microsoft.AspNetCore", csproj);
        Assert.DoesNotContain("UseWPF", csproj);
        Assert.DoesNotContain("UseWindowsForms", csproj);
    }

    [Fact]
    public void Infrastructure_ReferencesOnlyCore()
    {
        var csproj = ReadProjectFile("Shoggoth.Infrastructure");
        var references = Regex.Matches(csproj, "<ProjectReference[^>]*Include=\"([^\"]+)\"");
        Assert.All(references, match => Assert.Contains("Shoggoth.Core", match.Groups[1].Value));
    }
}