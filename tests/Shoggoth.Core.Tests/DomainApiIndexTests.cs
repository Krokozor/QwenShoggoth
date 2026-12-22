using System.Reflection;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Scripts;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Push-контур discoverability V2 (SCRIPT_BUNDLES волна 4): роль-гейт индекса
/// в промпте и дрейф-гард компактного рендера (все публичные методы фасада —
/// в индексе; источник истины — тип фасада, рукописных копий нет).
/// </summary>
public class DomainApiIndexTests
{
    [Fact]
    public void Worker_GetEmptyIndex()
    {
        Assert.Equal(string.Empty, DomainApiIndex.Render(AgentRole.Worker));
    }

    [Fact]
    public void Director_GetIndexWithSignatures()
    {
        var index = DomainApiIndex.Render(AgentRole.Director);

        Assert.Contains("# Domain API (V2)", index);
        Assert.Contains("// agents/v1", index);
        Assert.Contains("describe_api", index);
        foreach (var method in typeof(AgentsFacade)
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            Assert.Contains(method.Name + "(", index);
        }
    }

    [Fact]
    public void Manager_GetIndex()
    {
        Assert.NotEmpty(DomainApiIndex.Render(AgentRole.Manager));
    }

    [Fact]
    public void CompactRender_DriftGuard_AllPublicMethods()
    {
        var compact = FacadeDocs.RenderCompact(FacadeDocs.AgentsDomain);
        foreach (var method in typeof(AgentsFacade)
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            Assert.Contains(method.Name + "(", compact);
        }
    }

    [Fact]
    public void CompactRender_WithoutDescriptions()
    {
        // Push-бюджет: компактный вариант не несёт описаний из [ScriptApiDoc]
        // (они живут в pull-контуре Render).
        var compact = FacadeDocs.RenderCompact(FacadeDocs.AgentsDomain);
        var full = FacadeDocs.Render(FacadeDocs.AgentsDomain);
        Assert.True(compact.Length < full.Length);
        Assert.DoesNotContain("Spawn an agent by profile", compact);
    }
}