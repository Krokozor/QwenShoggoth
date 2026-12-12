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

    // ── ROLE_TOOL_ACCESS: stance + overrides ──────────────────────────────

    [Fact]
    public void StanceDeny_DeniesUnlistedTools()
    {
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Deny };

        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "write_file"));
    }

    [Fact]
    public void StanceAllow_AllowsUnlistedTools()
    {
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Allow };

        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
    }

    [Fact]
    public void LegacyProfile_StanceDerivedFromAllowed()
    {
        // Stance=null (legacy): пустой AllowedTools → Allow, непустой → Deny.
        var allowAll = new AgentProfile { Id = "p" };
        Assert.Equal(ToolStance.Allow, allowAll.EffectiveStance);
        Assert.True(ToolPolicy.IsRegistryAllowed(allowAll, "any"));

        var whitelist = new AgentProfile { Id = "p", AllowedTools = ["read_file"] };
        Assert.Equal(ToolStance.Deny, whitelist.EffectiveStance);
        Assert.True(ToolPolicy.IsRegistryAllowed(whitelist, "read_file"));
        Assert.False(ToolPolicy.IsRegistryAllowed(whitelist, "write_file"));
    }

    [Fact]
    public void SetAllowed_DenyStance_AddsToAllowed()
    {
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Deny };

        ToolPolicy.SetAllowed(profile, "read_file", allowed: true);

        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.Contains("read_file", profile.AllowedTools);
        Assert.DoesNotContain("read_file", profile.DeniedTools);
    }

    [Fact]
    public void SetAllowed_AllowStance_AddsToDenied()
    {
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Allow };

        ToolPolicy.SetAllowed(profile, "read_file", allowed: false);

        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.Contains("read_file", profile.DeniedTools);
        Assert.DoesNotContain("read_file", profile.AllowedTools);
    }

    [Fact]
    public void SetAllowed_AllowStance_RemoveFromDenied_DoesNotAddToAllowed()
    {
        // stance=Allow: тулза в DeniedTools; снимаем запрет — достаточно убрать из
        // DeniedTools, в AllowedTools дублировать не нужно (stance и так разрешает).
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Allow, DeniedTools = ["read_file"] };

        ToolPolicy.SetAllowed(profile, "read_file", allowed: true);

        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.Empty(profile.DeniedTools);
        Assert.Empty(profile.AllowedTools);
    }

    [Fact]
    public void SetAllowed_DenyStance_RemoveFromAllowed_DoesNotAddToDenied()
    {
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Deny, AllowedTools = ["read_file"] };

        ToolPolicy.SetAllowed(profile, "read_file", allowed: false);

        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.Empty(profile.AllowedTools);
        Assert.Empty(profile.DeniedTools);
    }

    [Fact]
    public void SetAllowed_NeverInBothLists()
    {
        var profile = new AgentProfile { Id = "p" };

        ToolPolicy.SetAllowed(profile, "read_file", allowed: false);
        Assert.Contains("read_file", profile.DeniedTools);
        Assert.DoesNotContain("read_file", profile.AllowedTools);

        ToolPolicy.SetAllowed(profile, "read_file", allowed: true);
        Assert.DoesNotContain("read_file", profile.DeniedTools);
    }

    [Fact]
    public void SetAllowed_IsCaseInsensitive()
    {
        var profile = new AgentProfile { Id = "p", Stance = ToolStance.Allow, DeniedTools = ["Read_File"] };

        // Разрешаем «read_file», хотя в DeniedTools лежит «Read_File» — регистр игнорируется.
        ToolPolicy.SetAllowed(profile, "read_file", allowed: true);

        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.Empty(profile.DeniedTools);
    }

    [Fact]
    public void AllowAll_ClearsListsAndSetsStance()
    {
        var profile = new AgentProfile
        {
            Id = "p",
            Stance = ToolStance.Deny,
            AllowedTools = ["read_file"],
            DeniedTools = ["write_file"],
        };

        ToolPolicy.AllowAll(profile);

        Assert.Equal(ToolStance.Allow, profile.Stance);
        Assert.Empty(profile.AllowedTools);
        Assert.Empty(profile.DeniedTools);
        Assert.True(ToolPolicy.IsRegistryAllowed(profile, "anything"));
    }

    [Fact]
    public void DenyAll_ClearsListsAndSetsStance_TerminalStays()
    {
        var profile = new AgentProfile
        {
            Id = "p",
            Stance = ToolStance.Allow,
            AllowedTools = ["read_file"],
        };

        ToolPolicy.DenyAll(profile);

        Assert.Equal(ToolStance.Deny, profile.Stance);
        Assert.Empty(profile.AllowedTools);
        Assert.Empty(profile.DeniedTools);
        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        // Терминальные тулзы — примитивы коммуникации: stance на них не действует.
        Assert.True(ToolPolicy.IsTerminalAllowed(profile, "send_message"));
    }

    // ── Baseline: «сброс к дефолтам» (ROLE_TOOL_ACCESS) ────────────────────

    [Fact]
    public void CaptureBaseline_CopiesCurrentAccess()
    {
        var profile = new AgentProfile
        {
            Id = "p",
            Stance = ToolStance.Deny,
            AllowedTools = ["read_file"],
            DeniedTools = ["shell"],
        };

        var baseline = ToolPolicy.CaptureBaseline(profile);

        Assert.Equal(ToolStance.Deny, baseline.Stance);
        Assert.Equal(["read_file"], baseline.AllowedTools);
        Assert.Equal(["shell"], baseline.DeniedTools);
    }

    [Fact]
    public void CaptureBaseline_IsADeepCopy()
    {
        var profile = new AgentProfile { Id = "p", AllowedTools = ["a"] };

        var baseline = ToolPolicy.CaptureBaseline(profile);
        baseline.AllowedTools.Add("b");

        // Изменение снапшота не задевает профиль.
        Assert.Equal(["a"], profile.AllowedTools);
    }

    [Fact]
    public void ApplyBaseline_RestoresAccess()
    {
        var profile = new AgentProfile
        {
            Id = "p",
            Stance = ToolStance.Deny,
            AllowedTools = ["read_file"],
            DeniedTools = ["shell"],
        };
        var baseline = ToolPolicy.CaptureBaseline(profile);

        // «Порча» профиля.
        profile.Stance = ToolStance.Allow;
        profile.AllowedTools.Clear();
        profile.DeniedTools.Clear();

        ToolPolicy.ApplyBaseline(profile, baseline);

        Assert.Equal(ToolStance.Deny, profile.Stance);
        Assert.Equal(["read_file"], profile.AllowedTools);
        Assert.Equal(["shell"], profile.DeniedTools);
    }

    [Fact]
    public void ResetToBaseline_WithBaseline_UsesItNotDirector()
    {
        var director = new AgentProfile { Id = "director", DeniedTools = ["director_denied"] };
        var profile = new AgentProfile
        {
            Id = "worker",
            ToolBaseline = new ToolAccessBaseline { DeniedTools = ["baseline_denied"] },
        };

        ToolPolicy.ResetToBaseline(profile, director);

        Assert.Equal(["baseline_denied"], profile.DeniedTools);
    }

    [Fact]
    public void ResetToBaseline_NoBaseline_FallsBackToDirector()
    {
        var director = new AgentProfile { Id = "director", AllowedTools = ["a"], DeniedTools = ["b"] };
        var profile = new AgentProfile { Id = "worker", AllowedTools = ["x"], DeniedTools = ["y"] };
        // Baseline нет (легаси-профиль).

        ToolPolicy.ResetToBaseline(profile, director);

        Assert.Equal(["a"], profile.AllowedTools);
        Assert.Equal(["b"], profile.DeniedTools);
        Assert.Null(profile.Stance); // stance директора (не задан → выводится из AllowedTools)
    }

    [Fact]
    public void ResetToBaseline_NoBaselineNoDirector_NoOp()
    {
        var profile = new AgentProfile { Id = "p", AllowedTools = ["a"] };

        ToolPolicy.ResetToBaseline(profile, director: null);

        Assert.Equal(["a"], profile.AllowedTools);
    }

    [Fact]
    public void SetAllowed_LegacyWhitelist_RemoveLastAllowed_StaysDeny()
    {
        // Легаси-white-list (Stance=null, AllowedTools=[одна тулза]): снятие последней
        // разрешённой тулзы не должно переворачивать роль в «разрешить всё» — stance
        // материализуется из производного значения ДО мутации списков (иначе, как
        // только AllowedTools опустеет, производный stance переключится с Deny на
        // Allow, и переключение сдвинет не только нажатую ячейку, а все остальные).
        var profile = new AgentProfile { Id = "p", AllowedTools = ["read_file"] };

        ToolPolicy.SetAllowed(profile, "read_file", allowed: false);

        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "read_file"));
        Assert.False(ToolPolicy.IsRegistryAllowed(profile, "shell")); // остаётся запрещена
        Assert.Equal(ToolStance.Deny, profile.Stance); // материализован, не null
    }
}