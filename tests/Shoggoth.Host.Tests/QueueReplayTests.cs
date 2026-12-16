using Shoggoth.Core.Slots;
using System.Text.Json;

namespace Shoggoth.Host.Tests;

public class QueueReplayTests
{
    static string Case(string steps, string grants = "", int active = 0) =>
        $$"""{"version":1,"steps":[{{steps}}],"expected":[{{grants}}],"active":{{active}}}""";

    [Fact]
    public async Task ZeroCapacityThenFifoByPriorityAndCancellation()
    {
        var result = await QueueReplay.RunAsync(QueueReplay.Example);
        Assert.True(result.Matches);
        Assert.Equal([2, 3, 1], result.Grants);
        Assert.Equal(0, result.Active);
        Assert.True((await QueueReplay.RunAsync(result.Json)).Matches);
    }

    [Fact]
    public async Task ShrinkDoesNotRevokeOrWakeEarly()
    {
        var result = await QueueReplay.RunAsync(Case("""
            ["capacity",2],["acquire",1,0],["acquire",2,0],["capacity",0],
            ["acquire",3,1],["release",1],["release",2],["cancel",3],["capacity",1]
            """, "1,2"));
        Assert.True(result.Matches);
    }

    [Fact]
    public async Task CancellationJustAfterGrantReleasesOnlyItsLease()
    {
        var result = await QueueReplay.RunAsync(Case("""
            ["acquire",1,2],["acquire",2,1],["capacity",1],["cancel",1],["release",2]
            """, "1,2"));
        Assert.True(result.Matches);
        Assert.Equal(0, result.Active);
        await Assert.ThrowsAsync<JsonException>(() => QueueReplay.RunAsync(Case("""["capacity",0]""", "1,1")));
    }

    [Fact]
    public async Task ShowsFirstMismatchAndRemainingLeases()
    {
        var result = await QueueReplay.RunAsync(Case("""["capacity",1],["acquire",7,1]""", "8"));
        Assert.False(result.Matches);
        Assert.Equal(1, result.Mismatch);
        Assert.Equal(1, result.Active);
    }

    [Theory]
    [InlineData("[\"acquire\",2,0],[\"acquire\",2,0]")]
    [InlineData("[\"release\",3]")]
    [InlineData("[\"model\",1]")]
    [InlineData("[\"gpu\",1]")]
    [InlineData("[\"capacity\",-1]")]
    [InlineData("[\"capacity\",1,2]")]
    [InlineData("[\"cancel\",9]")]
    public async Task RejectsInvalidOperations(string steps) =>
        await Assert.ThrowsAsync<JsonException>(() => QueueReplay.RunAsync(Case(steps)));

    [Fact]
    public async Task RejectsUnknownAndOversizeData()
    {
        var json = Case("""["capacity",0]""");
        foreach (var invalid in new[] {
            json.Replace("version\":1", "version\":2"),
            json.Replace("version", "extra\":0,\"version"),
            json.Replace("version", "version\":1,\"version"),
            new string(' ', 65537) + json,
            Case(string.Join(",", Enumerable.Repeat("[\"capacity\",0]", 257))),
            Case(new string('[', 10) + new string(']', 10))
        })
            await Assert.ThrowsAnyAsync<JsonException>(() => QueueReplay.RunAsync(invalid));
    }

    [Fact]
    public async Task ARealCancellationRaceReturnsThePermit()
    {
        for (var i = 0; i < 32; i++)
        {
            var gate = new PriorityGate(1);
            await gate.AcquireAsync(0);
            using var cancel = new CancellationTokenSource();
            var waiter = gate.AcquireAsync(0, cancel.Token);
            await Task.WhenAll(Task.Run(gate.Release), Task.Run(() => cancel.Cancel()));
            try { await waiter.WaitAsync(TimeSpan.FromSeconds(1)); gate.Release(); }
            catch (OperationCanceledException) { }
            Assert.Equal(0, gate.Active);
            Assert.Equal(0, gate.WaitCount);
        }
    }
}
