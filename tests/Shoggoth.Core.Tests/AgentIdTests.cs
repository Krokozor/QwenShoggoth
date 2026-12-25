using Shoggoth.Core.Agents;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Сахар скриптов (фидбек agents_api): сравнение AgentId со строкой id без
/// .Value/ToString-костылей. Явного приведения string → AgentId нет намеренно.
/// </summary>
public class AgentIdTests
{
    [Fact]
    public void Compare_WithString_Operators()
    {
        var id = new AgentId("1d60c680");

        Assert.True(id == "1d60c680");
        Assert.False(id == "other");
        Assert.True(id != "other");
        Assert.False(id != "1d60c680");
    }

    [Fact]
    public void Compare_WithAgentId_RecordEqualityStillWorks()
    {
        var id = new AgentId("1d60c680");
        Assert.True(id == new AgentId("1d60c680"));
        Assert.False(id == new AgentId("other"));
    }
}