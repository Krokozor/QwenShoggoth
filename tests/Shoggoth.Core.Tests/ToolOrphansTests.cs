using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Детекция осиротевших записей (ROLE_TOOL_ACCESS §6): ссылки на тулзы, которых нет
/// в текущей модели. Критично, что валидные тулзы НЕ помечаются (иначе ручной flush
/// вычистил бы живые настройки).
/// </summary>
public class ToolOrphansTests
{
    private static readonly HashSet<string> Valid = new(
        new[] { "read_file", "shell", "send_message" }, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ValidTools_NotFlagged()
    {
        // Страховка деструктивной операции: живые тулзы не должны считаться сиротами.
        var profiles = new[]
        {
            new AgentProfile { Id = "p", AllowedTools = ["read_file"], DeniedTools = ["shell"] },
        };

        var orphans = ToolOrphans.Scan(["read_file", "shell"], profiles, Valid);

        Assert.Empty(orphans);
    }

    [Fact]
    public void OrderOverride_UnknownTool_Flagged()
    {
        var orphans = ToolOrphans.Scan(["ghost_tool", "read_file"], [], Valid);

        var orphan = Assert.Single(orphans);
        Assert.Equal("ghost_tool", orphan.ToolName);
        Assert.Equal(ToolOrphanKind.Order, orphan.Kind);
        Assert.Null(orphan.ProfileId);
    }

    [Fact]
    public void StaleAllowedAndDenied_FlaggedWithProfile()
    {
        var profiles = new[]
        {
            new AgentProfile { Id = "worker", AllowedTools = ["old_tool"], DeniedTools = ["banned_tool"] },
        };

        var orphans = ToolOrphans.Scan([], profiles, Valid);

        Assert.Equal(2, orphans.Count);
        Assert.Contains(orphans, o => o.ToolName == "old_tool" && o.Kind == ToolOrphanKind.Allowed && o.ProfileId == "worker");
        Assert.Contains(orphans, o => o.ToolName == "banned_tool" && o.Kind == ToolOrphanKind.Denied && o.ProfileId == "worker");
    }

    [Fact]
    public void CaseInsensitive_MatchesValidTools()
    {
        // Valid — OrdinalIgnoreCase; «READ_FILE» и «Shell» должны считаться валидными.
        var profiles = new[]
        {
            new AgentProfile { Id = "p", AllowedTools = ["READ_FILE"], DeniedTools = ["Shell"] },
        };

        var orphans = ToolOrphans.Scan(["read_file"], profiles, Valid);

        Assert.Empty(orphans);
    }

    [Fact]
    public void EmptyInputs_NoOrphans()
    {
        Assert.Empty(ToolOrphans.Scan([], [], Valid));
    }

    [Fact]
    public void MultipleProfiles_EachChecked()
    {
        var profiles = new[]
        {
            new AgentProfile { Id = "a", DeniedTools = ["gone_a"] },
            new AgentProfile { Id = "b", DeniedTools = ["gone_b"] },
        };

        var orphans = ToolOrphans.Scan([], profiles, Valid);

        Assert.Equal(2, orphans.Count);
        Assert.Contains(orphans, o => o.ToolName == "gone_a" && o.ProfileId == "a");
        Assert.Contains(orphans, o => o.ToolName == "gone_b" && o.ProfileId == "b");
    }
}