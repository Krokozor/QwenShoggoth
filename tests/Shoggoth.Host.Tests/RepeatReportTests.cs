using Shoggoth.Core.Chat;

namespace Shoggoth.Host.Tests;

public class RepeatReportTests
{
    static List<ChatMessage> Pair(int i, string result = "secret", string args = "private", long? ms = 0) =>
    [
        new() { Id = i, Role = ChatRole.Assistant, ToolCalls = [new() { Id = "x", Name = "read", ArgumentsJson = args }] },
        new() { Id = i + 1, Role = ChatRole.Tool, ToolCallId = "x", DurationMs = ms, Content = result }
    ];

    [Fact]
    public void ReportsOneRunAndDoesNotExposeContent()
    {
        var report = RepeatReport.Find([..Pair(1), ..Pair(3), ..Pair(5), ..Pair(7)]);
        var run = Assert.Single(report);
        Assert.Equal((1, 7, 4), (run.First, run.Last, run.Count));
        Assert.DoesNotContain("private", run.ToString());
        Assert.DoesNotContain("secret", run.ToString());
    }

    [Fact]
    public void RollbackKeepingOnlyFirstAnswerInvalidatesTheJump()
    {
        var saved = Assert.Single(RepeatReport.Find([..Pair(1), ..Pair(3), ..Pair(5)]));
        Assert.False(saved.IsCurrent(Pair(1)));
        Assert.True(saved.IsCurrent([..Pair(1), ..Pair(3), ..Pair(5)]));
    }

    [Fact]
    public void GapsBreakTheSeries()
    {
        var missing = Pair(5);
        var ambiguous = Pair(5);
        ambiguous.Add(ambiguous[1]);
        var mismatched = Pair(5);
        mismatched[1].ToolCallId = "other";
        List<ChatMessage>[] gaps = [Pair(5, "changed"), Pair(5, args:"changed"), Pair(5, ms:null),
            [new() { Role = ChatRole.User }], [missing[0]], ambiguous, mismatched];
        foreach (var gap in gaps)
            Assert.Empty(RepeatReport.Find([..Pair(1), ..Pair(3), ..gap, ..Pair(7), ..Pair(9)]));
    }

    [Fact]
    public void MultipleCallsInOneAnswerCountOnce()
    {
        var pair = Pair(1);
        foreach (var id in new[] { "y", "z" })
        {
            pair[0].ToolCalls.Add(new ToolCall { Id = id, Name = "read", ArgumentsJson = "private" });
            pair.Add(new ChatMessage { Role = ChatRole.Tool, ToolCallId = id, DurationMs = 0, Content = "secret" });
        }
        Assert.Empty(RepeatReport.Find(pair));
        Assert.Equal(3, Assert.Single(RepeatReport.Find([..pair, ..Pair(7), ..Pair(9)])).Count);
    }

    [Fact]
    public void ReportKeepsLatestTwenty()
    {
        var history = Enumerable.Range(0, 63).SelectMany(i => Pair(i * 2 + 1, (i / 3).ToString())).ToList();
        var report = RepeatReport.Find(history);
        Assert.Equal(20, report.Count);
        Assert.Contains(report, x => x.Last == 125);
    }
}
