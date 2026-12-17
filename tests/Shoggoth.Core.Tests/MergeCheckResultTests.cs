using Shoggoth.Core.Review;

namespace Shoggoth.Core.Tests;

public sealed class MergeCheckResultTests
{
    private static readonly MergeCheckResult Passed = new(
        new MergeInputs("card", "base", "task", "agent", "config"),
        DateTimeOffset.UnixEpoch, MergeCheckStatus.Passed, new string('a', 40),
        "dotnet test", ExitCode: 0, Executed: 1, Log: "", CheckId: "check", Revision: 0);

    [Fact]
    public void CanMerge_AcceptsCompleteReportWithSha1OrSha256Tree()
    {
        Assert.True(Passed.CanMerge);
        Assert.True((Passed with { Tree = new string('B', 64) }).CanMerge);
    }

    [Theory]
    [InlineData(MergeCheckStatus.MergeFailed)]
    [InlineData(MergeCheckStatus.Failed)]
    [InlineData(MergeCheckStatus.TimedOut)]
    [InlineData(MergeCheckStatus.Unverified)]
    [InlineData(MergeCheckStatus.NoTests)]
    public void CanMerge_RejectsUnsuccessfulStatusDespitePassingCounters(MergeCheckStatus status)
        => Assert.False((Passed with { Status = status }).CanMerge);

    [Fact]
    public void CanMerge_RequiresSuccessfulExitAndExecutedTests()
    {
        Assert.False((Passed with { ExitCode = null }).CanMerge);
        Assert.False((Passed with { ExitCode = 1 }).CanMerge);
        Assert.False((Passed with { Executed = null }).CanMerge);
        Assert.False((Passed with { Executed = 0 }).CanMerge);
        Assert.False((Passed with { Executed = -1 }).CanMerge);
    }

    [Fact]
    public void CanMerge_RequiresCheckIdAndNonNegativeRevision()
    {
        Assert.False((Passed with { CheckId = null }).CanMerge);
        Assert.False((Passed with { CheckId = " " }).CanMerge);
        Assert.False((Passed with { Revision = null }).CanMerge);
        Assert.False((Passed with { Revision = -1 }).CanMerge);
    }

    [Fact]
    public void CanMerge_RejectsMissingOrMalformedTree()
    {
        Assert.False((Passed with { Tree = null }).CanMerge);
        Assert.False((Passed with { Tree = new string('a', 41) }).CanMerge);
        Assert.False((Passed with { Tree = new string('a', 39) + "g" }).CanMerge);
    }
}
