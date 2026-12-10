using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Xunit;

namespace Shoggoth.Core.Tests;

public class SlotManagerTests
{
    private static SlotManager CreateManager(int failureThreshold = 3, TimeSpan? cooldown = null) =>
        new(
        [
            new ServerEndpoint { Id = "low", BaseUrl = "http://low/v1", Priority = 1 },
            new ServerEndpoint { Id = "high", BaseUrl = "http://high/v1", Priority = 10 },
        ],
        endpoint => new MarkerLlmClient(endpoint.BaseUrl),
        cooldown,
        failureThreshold);

    [Fact]
    public void ResolveEndpoint_PicksHighestPriority()
    {
        var manager = CreateManager();
        Assert.Equal("high", manager.ResolveEndpoint(null).Id);
    }

    [Fact]
    public void ResolveEndpoint_PinnedWins()
    {
        var manager = CreateManager();
        Assert.Equal("low", manager.ResolveEndpoint("low").Id);
    }

    [Fact]
    public void ResolveEndpoint_PinnedDown_FallbackToAvailable()
    {
        var manager = CreateManager(failureThreshold: 1);
        manager.ReportFailure("low");

        Assert.Equal(EndpointState.Down, manager.GetState("low"));
        Assert.Equal("high", manager.ResolveEndpoint("low").Id);
    }

    [Fact]
    public void ResolveEndpoint_AllDown_Throws()
    {
        var manager = CreateManager(failureThreshold: 1);
        manager.ReportFailure("low");
        manager.ReportFailure("high");

        Assert.Throws<InvalidOperationException>(() => manager.ResolveEndpoint(null));
    }

    [Fact]
    public void Failures_ReachThreshold_MarkDown()
    {
        var manager = CreateManager(failureThreshold: 2);
        manager.ReportFailure("high");
        Assert.Equal(EndpointState.Up, manager.GetState("high"));

        manager.ReportFailure("high");
        Assert.Equal(EndpointState.Down, manager.GetState("high"));
    }

    [Fact]
    public void Success_AfterFailures_ResetsToUp()
    {
        var manager = CreateManager(failureThreshold: 2);
        manager.ReportFailure("high");
        manager.ReportFailure("high");
        manager.ReportSuccess("high");

        Assert.Equal(EndpointState.Up, manager.GetState("high"));
    }

    [Fact]
    public void DownEndpoint_HalfOpenAfterCooldown()
    {
        var manager = CreateManager(failureThreshold: 1, cooldown: TimeSpan.Zero);
        manager.ReportFailure("high");
        Assert.Equal(EndpointState.Down, manager.GetState("high"));

        // нулевой cooldown — сразу доступна для пробы (half-open)
        Assert.Equal("high", manager.ResolveEndpoint(null).Id);
    }

    [Fact]
    public async Task Resolve_SuccessfulStream_ReportsHealth()
    {
        var manager = CreateManager();
        var client = manager.Resolve(null);

        await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
        }

        Assert.Equal(EndpointState.Up, manager.GetState("high"));
    }

    [Fact]
    public async Task Resolve_FailingStream_MarksDown()
    {
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "only", BaseUrl = "http://only/v1" }],
            _ => new FailingLlmClient(),
            failureThreshold: 1);
        var client = manager.Resolve(null);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(new LlmRequest { Messages = [] }))
            {
            }
        });

        Assert.Equal(EndpointState.Down, manager.GetState("only"));
    }

    private sealed class MarkerLlmClient : ILlmClient
    {
        public string BaseUrl { get; }

        public MarkerLlmClient(string baseUrl) => BaseUrl = baseUrl;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class FailingLlmClient : ILlmClient
    {
        // Обычный метод, бросающий на вызове: асинхронному итератору нужен yield,
        // а нам важно, чтобы отказ случился при старте стрима.
        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("server down");
    }
}