namespace Shoggoth.Host.Tests;

public class CanvasRefreshTests
{
    [Theory]
    [InlineData(100)]
    [InlineData(250)]
    public void LastChangeIsVisibleWithoutMovingDeadline(int interval)
    {
        var clock = new Clock();
        var visible = new List<string>();
        var text = "A";
        using var refresh = new CanvasRefresh(TimeSpan.FromMilliseconds(interval), () => visible.Add(text), clock);
        refresh.Request();
        clock.Now = 1;
        text += "B";
        refresh.Request();
        clock.Now = interval - 1;
        text += "C";
        refresh.Request();
        Assert.Equal(["A"], visible);
        Assert.Equal(interval, clock.Due);
        clock.Tick();
        Assert.Equal(["A", "ABC"], visible);
        Assert.Null(clock.Due);
    }

    [Fact]
    public void DisposedGenerationIgnoresQueuedCallback()
    {
        var clock = new Clock();
        int calls = 0;
        var refresh = new CanvasRefresh(TimeSpan.FromMilliseconds(250), () => calls++, clock);
        refresh.Request();
        refresh.Request();
        refresh.Dispose();
        clock.Tick();
        refresh.Request();
        Assert.Equal(1, calls);
    }

    internal sealed class Clock : TimeProvider
    {
        public long Now;
        public long? Due;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
        private Action? _tick;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan delay, TimeSpan period)
        {
            Due = Now + (long)delay.TotalMilliseconds;
            _tick = () => callback(state);
            return new TimerStub();
        }

        public void Tick()
        {
            Now = Due!.Value;
            Due = null;
            _tick!();
        }

        private sealed class TimerStub : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
