using Shoggoth.Core.Review;

namespace Shoggoth.Core.Tests;

public sealed class TrxSummaryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("shoggoth_trx_").FullName;

    private void Write(string name, string outcome, string extraCounters = "")
    {
        File.WriteAllText(Path.Combine(_directory, name + ".trx"), $"""
            <TestRun>
              <ResultSummary outcome="{outcome}">
                <Counters executed="2" passed="2" failed="0" {extraCounters} />
              </ResultSummary>
            </TestRun>
            """);
    }

    [Theory]
    [InlineData("Timeout", "")]
    [InlineData("NotRunnable", "")]
    [InlineData("Completed", "error='1'")]
    [InlineData("Completed", "passedButRunAborted='1'")]
    public void FailedRunInOneReport_CannotBeOutvotedByPassingCounters(string outcome, string counters)
    {
        Write("ok", "Completed");
        Write("interrupted", outcome, counters);
        var summary = TrxSummary.Read(_directory);
        Assert.NotNull(summary);
        Assert.True(summary.Failed);
    }

    [Theory]
    [InlineData("Unknown", "")]
    [InlineData("Completed", "total='1'")]
    [InlineData("Completed", "timeout='invalid'")]
    public void UnreliableSummary_CannotConfirmSuccess(string outcome, string counters)
    {
        Write("bad", outcome, counters);
        Assert.Null(TrxSummary.Read(_directory));
    }

    [Theory]
    [InlineData("<ResultSummary>", "</ResultSummary></TestRun>")]
    [InlineData("<ResultSummary outcome='Completed'>", "</ResultSummary><ResultSummary outcome='Passed'/></TestRun>")]
    [InlineData("<ResultSummary outcome='Completed'>", "")]
    public void MissingOutcomeDuplicateSummaryOrTruncatedXml_RejectsWholeRun(string start, string end)
    {
        Write("ok", "Completed");
        File.WriteAllText(Path.Combine(_directory, "broken.trx"),
            $"<TestRun>{start}<Counters executed='2' passed='2' failed='0'/>{end}");
        Assert.Null(TrxSummary.Read(_directory));
    }

    [Fact]
    public void SkippedTests_DoNotCountAsExecuted()
    {
        Write("first", "Completed", "total='3' notExecuted='1'");
        Write("second", "Passed", "total='2'");
        Assert.Equal(new TrxSummary(4, false), TrxSummary.Read(_directory));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
