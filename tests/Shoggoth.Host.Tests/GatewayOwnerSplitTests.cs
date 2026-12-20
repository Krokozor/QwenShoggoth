using System.Net.Http.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Адресный режим разводит capacity по владельцам: у каждого свой endpoint
/// (слоты, профиль, приоритет), выбор исполнителя ограничен его устройствами.
/// </summary>
public sealed class GatewayOwnerSplitTests : IDisposable
{
    private const string JevDevice = "000000000001", SosDevice = "000000000002";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-owner-split-");
    private readonly FakeGateway _gateway = new();

    [Fact]
    public async Task OwnersGetSeparateEndpointsWithOwnSlotsAndProfiles()
    {
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        var endpoints = slots.RoutedEndpoints.Where(e => e.GatewayManaged).ToArray();
        Assert.Equal(2, endpoints.Length);
        var jev = endpoints.Single(e => e.GatewayOwner == "jev");
        var sos = endpoints.Single(e => e.GatewayOwner == "sos");
        Assert.EndsWith("-jev", jev.Id, StringComparison.Ordinal);
        Assert.EndsWith("-sos", sos.Id, StringComparison.Ordinal);
        Assert.Equal(1, jev.MaxParallel);
        Assert.Equal(1, sos.MaxParallel);
        Assert.Equal(2, discovery.Status.Models.Count);
        Assert.Equal("@jev", discovery.Status.Models.Single(m => m.Id == jev.Id).Owners);
        Assert.Equal("@sos", discovery.Status.Models.Single(m => m.Id == sos.Id).Owners);
    }

    [Fact]
    public async Task PreferenceChoosesOwnerEndpoint()
    {
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        var sos = slots.RoutedEndpoints.Single(e => e.GatewayOwner == "sos");
        // Без Priority: выбор владельца — через список приоритетов, а не авто-порядок.
        Assert.Equal(sos.Id, slots.TryResolveFromPreference([sos.Id])!.Id);
    }

    [Fact]
    public async Task EndpointOnlyUsesOwnOwnerDevice()
    {
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        var jev = slots.RoutedEndpoints.Single(e => e.GatewayOwner == "jev");
        var lease = slots.AcquireTurnLease(jev.Id, 0, requirements: new(100, 512, false, false));
        try
        {
            await foreach (var _ in lease.Client.StreamAsync(new LlmRequest
            {
                Messages = [new ChatMessage { Role = ChatRole.User, Content = "hi" }],
                MaxTokens = 128
            })) { }
        }
        finally { lease.Release(); }
        Assert.Equal($"/p/YQ/v1/slots/{JevDevice}/chat/completions", Assert.Single(_gateway.Posts));
    }

    [Fact]
    public async Task UnlinkedDevicesKeepModelLevelId()
    {
        _gateway.Owners = false;
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        var endpoint = Assert.Single(slots.RoutedEndpoints, e => e.GatewayManaged);
        Assert.Null(endpoint.GatewayOwner);
        Assert.StartsWith("gw-a-", endpoint.Id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JunkOwnerMergesIntoUnlinkedPool()
    {
        // «a b» — невалидный аккаунт (пробел): не получает свой endpoint, а сливается
        // в общий пул без привязки (тот же пул, что и у устройств без owner).
        _gateway.SecondOwner = "a b";
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        var endpoints = slots.RoutedEndpoints.Where(e => e.GatewayManaged).ToArray();
        Assert.Equal(2, endpoints.Length);
        Assert.NotNull(endpoints.Single(e => e.GatewayOwner == "jev"));
        var unlinked = endpoints.Single(e => e.GatewayOwner is null);
        Assert.StartsWith("gw-a-", unlinked.Id, StringComparison.Ordinal);
    }

    private GatewayDiscovery CreateDiscovery(out SlotManager slots)
    {
        slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, _gateway, gateway: true),
            slotWaitTimeout: TimeSpan.FromSeconds(3));
        var routes = Path.Combine(_root.FullName, "routing.json");
        var source = Path.Combine(_root.FullName, "gateway.json");
        File.WriteAllText(routes, """{"Direct":false,"Gateway":true,"Compatibility":false}""");
        File.WriteAllText(source, """{"Url":"https://gateway.invalid/v1","ApiKey":"test-key"}""");
        return new GatewayDiscovery(slots, new RoutingConfig(slots, routes), source, _gateway);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class FakeGateway : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];
        public bool Owners = true;
        public string SecondOwner = "sos";

        private object Device(string id, string owner) => new
        {
            id, model = "a", context = 8192, available = true,
            generation = new string('b', 32), imageTransport = false,
            owner = Owners ? owner : null,
            capabilitiesByModel = new { a = new { maxOutputTokens = 8192 } }
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var row = new
                {
                    id = "a", n_ctx = 8192, total_slots = 2, free_slots = 2,
                    phantom_slots = 0, free_phantom_slots = 0, queued = 0
                };
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new
                    {
                        slotRouting = 1, models = new[] { row },
                        slots = new object[] { Device(JevDevice, "jev"), Device(SosDevice, SecondOwner) }
                    })
                });
            }
            Posts.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("data: [DONE]\n\n") });
        }
    }
}