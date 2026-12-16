using System.Net.Http.Json;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Llm;
using Xunit.Abstractions;

namespace Shoggoth.Host.Tests;

public sealed class AutoMixedWindowTests(ITestOutputHelper output) : IDisposable
{
    private const int Small = 262_144, Large = 524_288, Answer = 512;
    private const string First = "000000000001", Second = "000000000002";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-mixed-window-");
    private readonly FakeGateway _gateway = new();

    [Theory]
    [InlineData(Small, 300_000, Second)]
    [InlineData(Large, 300_000, First)]
    [InlineData(Small, Small - Answer, First)]
    public async Task AutoSendsOnceToDeviceThatFits(int firstWindow, int prompt, string expectedDevice)
    {
        _gateway.FirstWindow = firstWindow;
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        Assert.Equal(2, discovery.Status.Addressable);
        await GenerateAsync(slots, prompt);
        Assert.Equal($"/p/YQ/v1/slots/{expectedDevice}/chat/completions", Assert.Single(_gateway.Posts));
    }

    [Fact]
    public async Task ExplicitProfileLimitStillRejectsBeforePost()
    {
        _gateway.FirstWindow = Large;
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        slots.ModelProfiles.Save(Assert.Single(slots.RoutedEndpoints), new ModelProfile { ContextLimit = Small });
        await AssertRejectedBeforePost(slots);
    }

    [Fact]
    public async Task RefreshExcludesLargeDeviceWithoutGeneration()
    {
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        Assert.Equal(2, discovery.Status.Addressable);
        _gateway.DropGeneration = true;
        await discovery.RefreshAsync(default);
        Assert.Equal(1, discovery.Status.Addressable);
        Assert.Equal(Small, Assert.Single(slots.RoutedEndpoints).ContextLimit);
        await AssertRejectedBeforePost(slots);
    }

    [Fact]
    public async Task BusyLargeDeviceWaitsUntilRefreshAndReceivesExactlyOnePost()
    {
        _gateway.LargeAvailable = false;
        using var discovery = CreateDiscovery(out var slots);
        await discovery.RefreshAsync(default);
        var endpoint = Assert.Single(slots.RoutedEndpoints);
        var pending = GenerateAsync(slots, 300_000);
        var waiting = slots.WaitingFor(endpoint.Id);
        var sentBeforeRelease = _gateway.Posts.Count;
        _gateway.LargeAvailable = true;
        await discovery.RefreshAsync(default);
        await pending;
        Assert.Equal(1, waiting);
        Assert.Equal(0, sentBeforeRelease);
        Assert.Equal($"/p/YQ/v1/slots/{Second}/chat/completions", Assert.Single(_gateway.Posts));
    }

    [Fact]
    public async Task CompatibilityKeepsTheSharedWindow()
    {
        using var discovery = CreateDiscovery(out var slots, compatibility: true);
        await discovery.RefreshAsync(default);
        var route = Assert.Single(slots.RoutedEndpoints);
        Assert.False(route.ExactRouting);
        Assert.Equal(Small, route.ContextLimit);
    }

    private async Task AssertRejectedBeforePost(SlotManager slots)
    {
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => GenerateAsync(slots, 300_000));
        Assert.Contains("не помещаются в окно", error.Message);
        Assert.Empty(_gateway.Posts);
    }

    private GatewayDiscovery CreateDiscovery(out SlotManager slots, bool compatibility = false)
    {
        slots = new SlotManager([], e => new OpenAiLlmClient(e.BaseUrl, _gateway, gateway: true),
            slotWaitTimeout: TimeSpan.FromSeconds(3));
        var routes = Path.Combine(_root.FullName, "routing.json");
        var source = Path.Combine(_root.FullName, "gateway.json");
        File.WriteAllText(routes, JsonSerializer.Serialize(new { Direct = false, Gateway = true, Compatibility = compatibility }));
        File.WriteAllText(source, """{"Url":"https://gateway.invalid/v1","ApiKey":"test-key"}""");
        return new GatewayDiscovery(slots, new RoutingConfig(slots, routes), source, _gateway);
    }

    private async Task GenerateAsync(SlotManager slots, int prompt)
    {
        // Оценка текста в ContextCompactor равна длине в символах, делённой на четыре.
        var request = new LlmRequest
        {
            Messages = [new ChatMessage { Role = ChatRole.User, Content = new string('x', 4 * prompt) }],
            MaxTokens = Answer
        };
        var lease = slots.AcquireTurnLease(null, 0, requirements: new(prompt, Answer, false, false));
        try
        {
            await foreach (var _ in lease.Client.StreamAsync(request)) { }
        }
        finally
        {
            lease.Release();
            output.WriteLine($"POST count = {_gateway.Posts.Count}, paths = {string.Join(", ", _gateway.Posts)}");
        }
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class FakeGateway : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];
        public int FirstWindow { get; set; } = Small;
        public bool LargeAvailable { get; set; } = true;
        public bool DropGeneration { get; set; }

        private static object Device(string id, int context, bool available) => new
        {
            id, model = "a", context, available, generation = new string('b', 32),
            imageTransport = false, capabilitiesByModel = new { a = new { maxOutputTokens = 8192 } }
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/v1/capacity", path);
                var row = new
                {
                    id = "a", n_ctx = Math.Min(FirstWindow, Large), total_slots = 2, free_slots = LargeAvailable ? 2 : 1,
                    phantom_slots = 0, free_phantom_slots = 0, queued = 0
                };
                var second = JsonSerializer.SerializeToNode(Device(Second, Large, LargeAvailable))!.AsObject();
                if (DropGeneration) second.Remove("generation");
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new
                    {
                        slotRouting = 1, models = new[] { row },
                        slots = new[] { Device(First, FirstWindow, true), second }
                    })
                });
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            Posts.Add(path);
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("data: [DONE]\n\n") });
        }
    }
}
