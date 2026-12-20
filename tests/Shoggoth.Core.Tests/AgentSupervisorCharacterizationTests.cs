using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Characterization-тесты текущего поведения <see cref="AgentSupervisor"/>
/// (CONSOLIDATION, фронт AgentSupervisor): фиксируют поведение до выноса
/// подсистем, чтобы рефакторинг не менял семантику молча.
/// Первый срез — валидация серверных предпочтений и форматирующие хелперы.
/// </summary>
public class AgentSupervisorCharacterizationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_char_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AgentSupervisor _supervisor;

    public AgentSupervisorCharacterizationTests()
    {
        var store = new JsonFileStore(_root);
        var events = new FileEventLog(store);
        var kanban = new KanbanService(new JsonTaskBoard(store), events);
        var slots = new SlotManager(
            [
                new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1", Enabled = true },
                new ServerEndpoint { Id = "disabled", BaseUrl = "http://off/v1", Enabled = false },
            ],
            _ => new ScriptedLlmClient());
        _supervisor = new AgentSupervisor(new InMemoryToolRegistry(), events, kanban, slots);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // ── ValidateServerPreference (0 прямых тестов до этого файла) ───────────

    [Fact]
    public void ValidateServerPreference_Null_IsAuto_NoThrow()
        => _supervisor.ValidateServerPreference(null);

    [Fact]
    public void ValidateServerPreference_Empty_IsAuto_NoThrow()
        => _supervisor.ValidateServerPreference([]);

    [Fact]
    public void ValidateServerPreference_EnabledEndpoint_Ok()
        => _supervisor.ValidateServerPreference(["test"]);

    [Fact]
    public void ValidateServerPreference_UnknownEndpoint_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => _supervisor.ValidateServerPreference(["nope"]));
        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public void ValidateServerPreference_DisabledEndpoint_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => _supervisor.ValidateServerPreference(["disabled"]));
        Assert.Contains("disabled", ex.Message);
    }

    [Fact]
    public void ValidateServerPreference_UnknownAfterValid_Throws()
        => Assert.Throws<InvalidOperationException>(
            () => _supervisor.ValidateServerPreference(["test", "nope"]));

    // ── AgentCountNoun: склонение, границы 11–14 и сотни ────────────────────

    [Theory]
    [InlineData(0, "агентов")]
    [InlineData(1, "агент")]
    [InlineData(2, "агента")]
    [InlineData(3, "агента")]
    [InlineData(4, "агента")]
    [InlineData(5, "агентов")]
    [InlineData(11, "агентов")]
    [InlineData(12, "агентов")]
    [InlineData(13, "агентов")]
    [InlineData(14, "агентов")]
    [InlineData(15, "агентов")]
    [InlineData(21, "агент")]
    [InlineData(22, "агента")]
    [InlineData(25, "агентов")]
    [InlineData(101, "агент")]
    [InlineData(111, "агентов")]
    [InlineData(121, "агент")]
    public void AgentCountNoun_PicksRussianPlural(int count, string expected)
        => Assert.Equal(expected, AgentSupervisor.AgentCountNoun(count));

    // ── TruncateText ─────────────────────────────────────────────────────────

    [Fact]
    public void TruncateText_ShorterThanMax_ReturnsAsIs()
        => Assert.Equal("abc", AgentSupervisor.TruncateText("abc", 5));

    [Fact]
    public void TruncateText_ExactlyMax_ReturnsAsIs()
        => Assert.Equal("abc", AgentSupervisor.TruncateText("abc", 3));

    [Fact]
    public void TruncateText_LongerThanMax_CutsWithEllipsis()
        => Assert.Equal("abc…", AgentSupervisor.TruncateText("abcdef", 3));
}
