using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Core.Tests;

public sealed class GatewaySlotTests
{
    internal sealed class BusyHandler(string reason) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Attempts++;
            if (Attempts > 1)
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent("data: [DONE]\n\n") });
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent($$$"""{"error":{"message":"{{{reason}}}"}}"""),
            };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyGateway_WaitsForFreshCapacityAndKeepsServerHealthy(bool holdSlot)
    {
        using var handler = new BusyHandler("all_slots_busy");
        using var client = new OpenAiLlmClient(Remote().BaseUrl, handler, gateway: true);
        var slots = new SlotManager([], _ => client, failureThreshold: 1);
        slots.SyncGateway([(Remote(), 1)]);
        var gate = slots.GetGate("remote")!;
        var lease = holdSlot ? slots.AcquireTurnLease("remote", 0, "agent") : null;
        var llm = lease?.Client ?? slots.Resolve("remote", 0, "agent");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task Run()
        {
            await foreach (var _ in llm.StreamAsync(new LlmRequest { Messages = [] }, timeout.Token)) { }
        }

        await Assert.ThrowsAsync<LlmHttpStatusException>(Run);
        Assert.Equal(EndpointState.Up, slots.GetState("remote"));
        Assert.Equal(0, gate.Active);
        Assert.False(lease?.IsHeld ?? false);
        var next = Run();
        Assert.Equal(1, gate.WaitCount);
        slots.SyncGateway([(Remote(), 0)]);
        Assert.Equal(1, handler.Attempts);
        slots.SyncGateway([(Remote(), 1)]);
        await next;
        Assert.Equal(2, handler.Attempts);
        lease?.Release();
        Assert.Equal(0, gate.Active);
    }

    [Theory]
    [InlineData(false, "all_slots_busy")]
    [InlineData(true, "engine_busy")]
    public async Task OtherRateLimits_KeepExistingHealthPolicy(bool gateway, string reason)
    {
        using var handler = new BusyHandler(reason);
        using var client = new OpenAiLlmClient(Remote().BaseUrl, handler, gateway: gateway);
        var slots = new SlotManager([], _ => client, failureThreshold: 1);
        slots.SyncGateway([(Remote(), 1)]);
        await Assert.ThrowsAsync<LlmHttpStatusException>(async () =>
        {
            await foreach (var _ in slots.Resolve("remote").StreamAsync(new LlmRequest { Messages = [] })) { }
        });
        Assert.Equal(EndpointState.Down, slots.GetState("remote"));
        Assert.Equal(1, slots.GetGate("remote")!.Capacity);
    }

    private static ServerEndpoint Manual() => new()
    {
        Id = "manual",
        BaseUrl = "http://local/v1",
        MaxParallel = 1
    };

    private static ServerEndpoint Remote(int total = 1) => new()
    {
        Id = "remote",
        BaseUrl = "https://gateway.invalid/p/dGVzdA/v1",
        MaxParallel = total,
        GatewayManaged = true,
        ApiKey = "gateway-test-key"
    };

    [Theory]
    [InlineData(ServerRoute.Direct)]
    [InlineData(ServerRoute.Gateway)]
    public async Task SwitchRejectsRequestsQueuedForPreviousRoute(ServerRoute destination)
    {
        var client = new ScriptedLlmClient();
        var slots = new SlotManager([Manual()], _ => client);
        slots.SyncGateway([(Remote(), 1)]);
        var sourceId = destination == ServerRoute.Direct ? "remote" : "manual";
        var gate = slots.GetGate(sourceId)!;
        await gate.AcquireAsync(1);
        var request = new LlmRequest { Messages = [new ChatMessage { Role = ChatRole.User, Content = "test" }] };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var stream = slots.Resolve(sourceId, 0, "agent").StreamAsync(request, timeout.Token).GetAsyncEnumerator();
        var pending = stream.MoveNextAsync().AsTask();
        Assert.Equal(1, gate.WaitCount);
        Assert.Equal(new SlotWait(sourceId, false, 1), slots.QueueFor("agent"));
        slots.SetRoute(destination);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Null(slots.QueueFor("agent"));
        Assert.Equal(0, gate.WaitCount);
        Assert.Equal(1, gate.Active);
        gate.Release();
        Assert.Equal(0, gate.Active);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ExternalLoadDoesNotDoubleChargeLocalLeasesOrWakeOnShrink()
    {
        var slots = new SlotManager([Manual()], _ => new ScriptedLlmClient());
        slots.SyncGateway([(Remote(3), 3)]);
        var gate = slots.GetGate("remote")!;
        await gate.AcquireAsync(1);
        await gate.AcquireAsync(1);
        slots.SyncGateway([(Remote(), 0)]);
        var waiting = gate.AcquireAsync(1);
        gate.Release();
        Assert.False(waiting.IsCompleted);
        slots.SyncGateway([(Remote(3), 1)]);
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, gate.Active);
        gate.Release();
        gate.Release();
        slots.SyncGateway([(Remote(3), 0)]);
        Assert.Equal(0, gate.Capacity);
        Assert.Equal("manual", slots.ResolveEndpoint(null).Id);
    }

    [Fact]
    public void InvalidCapacityDoesNotApplyEarlierRows()
    {
        var slots = new SlotManager([Manual()], _ => new ScriptedLlmClient());
        var invalid = new ServerEndpoint
        {
            Id = "bad",
            BaseUrl = "https://gateway.invalid/bad/v1",
            GatewayManaged = true,
            MaxParallel = 1
        };
        Assert.Throws<ArgumentException>(() => slots.SyncGateway([(Remote(), 1), (invalid, 2)]));
        Assert.Equal("manual", Assert.Single(slots.Endpoints).Id);
    }

    [Fact]
    public void RemoteOnlyRouteKeepsManualConfigurationButDoesNotFallBackToIt()
    {
        var manual = Manual();
        var slots = new SlotManager([manual], _ => new ScriptedLlmClient());
        slots.SyncGateway([(Remote(), 1)]);
        slots.SetRoute(ServerRoute.Gateway);
        var gate = slots.GetGate("remote");
        Assert.Equal("remote", Assert.Single(slots.RoutedEndpoints).Id);
        Assert.Null(slots.TryResolveFromAllowed(["manual"], 1));

        var dir = Directory.CreateTempSubdirectory("shoggoth-servers-");
        try
        {
            var path = Path.Combine(dir.FullName, "servers.json");
            ServerConfigStore.Save(path, slots.Endpoints);
            Assert.Equal(manual.Id, Assert.Single(ServerConfigStore.Load(path)).Id);
            Assert.DoesNotContain("gateway-test-key", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }

        slots.SyncGateway([]);
        Assert.Empty(slots.RoutedEndpoints);
        Assert.Throws<InvalidOperationException>(() => slots.ResolveEndpoint(null));
        slots.SyncGateway([(Remote(), 1)]);
        Assert.Same(gate, slots.GetGate("remote"));
        slots.SetRoute(ServerRoute.Both);
        Assert.Same(manual, slots.ResolveEndpoint("manual"));
    }
}
