using System.Reflection;
using Shoggoth.Core.Scripts;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Генерируемые доки фасада (SCRIPT_BUNDLES волна 1, discoverability):
/// guard-тест дрейфа — каждый публичный метод фасада нести [ScriptApiDoc],
/// иначе доки молча расходятся с фасадом.
/// </summary>
public class FacadeDocsTests
{
    [Fact]
    public void Render_ContainsAllPublicMethods()
    {
        var docs = FacadeDocs.Render(FacadeDocs.AgentsDomain);

        foreach (var method in typeof(AgentsFacade)
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            Assert.Contains(method.Name + "(", docs);
        }
    }

    [Fact]
    public void DriftGuard_EveryPublicMethodHasScriptApiDoc()
    {
        foreach (var method in typeof(AgentsFacade)
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            Assert.NotNull(method.GetCustomAttribute<ScriptApiDocAttribute>());
        }
    }

    [Fact]
    public void Render_UnknownDomain_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => FacadeDocs.Render("nope"));
    }

    [Fact]
    public void Render_IncludesVersionHeader()
    {
        var docs = FacadeDocs.Render(FacadeDocs.AgentsDomain);
        Assert.Contains("// agents/v1", docs);
    }
}