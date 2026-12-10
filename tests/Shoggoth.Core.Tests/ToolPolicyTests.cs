using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ToolPolicyTests
{
    [Fact]
    public void EmptyAllowedMeansAll()
    {
        var profile = new AgentProfile { Id = "p" };

        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "any_tool"));
        Assert.True(ToolPolicy.IsTerminalAllowed(profile, "report_done"));
    }

    [Fact]
    public void AllowedWhitelistFilters()
    {
        var profile = new AgentProfile { Id = "p", AllowedTools = ["read_file"] };

        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "write_file"));
    }

    [Fact]
    public void DeniedBeatsAllowed()
    {
        var profile = new AgentProfile
        {
            Id = "p",
            AllowedTools = ["read_file"],
            DeniedTools = ["read_file"],
        };

        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
    }

    [Fact]
    public void DeniedIsCaseInsensitive()
    {
        var profile = new AgentProfile { Id = "p", DeniedTools = ["Read_File"] };

        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
    }

    [Fact]
    public void TerminalIgnoresAllowedWhitelist()
    {
        // Терминальные тулзы — примитивы коммуникации: AllowedTools их не фильтрует.
        var profile = new AgentProfile { Id = "p", AllowedTools = ["read_file"] };

        Assert.True(ToolPolicy.IsTerminalAllowed(profile, "report_done"));
    }

    [Fact]
    public void TerminalDeniedWorks()
    {
        var profile = new AgentProfile { Id = "p", DeniedTools = ["report_done"] };

        Assert.False(ToolPolicy.IsTerminalAllowed(profile, "report_done"));
        Assert.True(ToolPolicy.IsTerminalAllowed(profile, "ask_director"));
    }
}