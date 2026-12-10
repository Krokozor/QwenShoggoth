using Shoggoth.Core.Runtime;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// CHAT_STYLE_EDGES (волна 4): трекер поточных связей агент→агент
/// (рёбра-потоки графа /workspace).
/// </summary>
public class AgentLinkTrackerTests
{
    [Fact]
    public void Record_AddsLink()
    {
        var tracker = new AgentLinkTracker();
        var at = DateTimeOffset.UtcNow;

        tracker.Record("aaaaaaaa", "bbbbbbbb", at);

        var link = Assert.Single(tracker.List());
        Assert.Equal("aaaaaaaa", link.FromAgentId);
        Assert.Equal("bbbbbbbb", link.ToAgentId);
        Assert.Equal(at, link.LastAt);
    }

    [Fact]
    public void Record_DedupsByPair_UpdatesLastAt()
    {
        var tracker = new AgentLinkTracker();
        var t1 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var t2 = DateTimeOffset.UtcNow;

        tracker.Record("aaaaaaaa", "bbbbbbbb", t1);
        tracker.Record("aaaaaaaa", "bbbbbbbb", t2);

        var link = Assert.Single(tracker.List());
        Assert.Equal(t2, link.LastAt);
    }

    [Fact]
    public void Record_SkipsSelfAndEmpty()
    {
        var tracker = new AgentLinkTracker();

        tracker.Record("aaaaaaaa", "aaaaaaaa", DateTimeOffset.UtcNow);
        tracker.Record("", "bbbbbbbb", DateTimeOffset.UtcNow);
        tracker.Record("aaaaaaaa", "", DateTimeOffset.UtcNow);

        Assert.Empty(tracker.List());
    }

    [Fact]
    public void Fresh_OnlyWithinWindow()
    {
        var tracker = new AgentLinkTracker();
        var now = DateTimeOffset.UtcNow;

        tracker.Record("aaaaaaaa", "bbbbbbbb", now.AddSeconds(-5));   // свежая
        tracker.Record("cccccccc", "dddddddd", now.AddMinutes(-1));   // протухшая

        var fresh = tracker.Fresh(TimeSpan.FromSeconds(30), now);
        var link = Assert.Single(fresh);
        Assert.Equal("aaaaaaaa", link.FromAgentId);
    }

    [Fact]
    public void Cap_EvictsOldest()
    {
        var tracker = new AgentLinkTracker();
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 600; i++)
        {
            tracker.Record($"from{i:D8}", "to", now.AddSeconds(i));
        }

        var links = tracker.List();
        Assert.Equal(500, links.Count);
        // Вытеснены самые ранние (i=0..99), свежее осталось.
        Assert.DoesNotContain(links, l => l.FromAgentId == "from00000000");
        Assert.Contains(links, l => l.FromAgentId == "from00000599");
    }
}