using System.Net;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Core.Tests;

public sealed class QueueStatusTests
{
    private static LlmRequest Request() => new()
    {
        Messages = [new ChatMessage { Role = ChatRole.User, Content = "test" }]
    };

    private static async Task Drain(ILlmClient client, CancellationToken token, LlmRequest? request = null)
    {
        await foreach (var _ in client.StreamAsync(request ?? Request(), token)) { }
    }

    [Fact]
    public async Task PriorityAndFifoRecomputeAfterCancellationAndAdmission()
    {
        var client = new ScriptedLlmClient().EnqueueText("ok").EnqueueText("ok");
        var slots = new SlotManager([new ServerEndpoint
        {
            Id = "local", BaseUrl = "http://local/v1", MaxParallel = 1
        }], _ => client);
        var gate = slots.GetGate("local")!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var notifications = 0;
        slots.QueueChanged += () => throw new InvalidOperationException("observer");
        slots.QueueChanged += () => Interlocked.Increment(ref notifications);
        await gate.AcquireAsync(0, limit.Token);
        var first = Drain(slots.Resolve("local", 0, "first"), limit.Token);
        var second = Drain(slots.Resolve("local", 0, "second"), limit.Token);
        var urgent = Drain(slots.Resolve("local", 5, "urgent"), cancel.Token);
        Assert.Equal(new SlotWait("local", false, 1), slots.QueueFor("urgent"));
        Assert.Equal(2, slots.QueueFor("first")?.Position);
        Assert.Equal(2, slots.QueueFor("second")?.Ahead);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => urgent);
        Assert.Null(slots.QueueFor("urgent"));
        Assert.Equal(0, slots.QueueFor("first")?.Ahead);
        Assert.Equal(2, slots.QueueFor("second")?.Position);
        gate.Release();
        await Task.WhenAll(first, second);
        Assert.Null(slots.QueueFor("first"));
        Assert.Null(slots.QueueFor("second"));
        Assert.Equal(6, notifications);
        Assert.Equal(0, gate.Active);
    }

    private const string Header = "X-Shoggoth-Queue-Id";
    private const string Url = "https://gateway.invalid/p/dGVzdA/v1";

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    private static HttpResponseMessage Reply(string body = "data: [DONE]\n\n") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public async Task GatewayShowsOnlyThisRequestAndClearsOnAssignmentBeforeFirstToken()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int posts = 0, probes = 0;
        string? id = null;
        var observed = new List<(string? Auth, string? Id, string? Path)>();
        using var handler = new Handler(async (request, token) =>
        {
            string? ticket = request.Headers.TryGetValues(Header, out var ids) ? ids.Single() : null;
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                id = ticket;
                await release.Task.WaitAsync(token);
                return Reply();
            }
            observed.Add((request.Headers.Authorization?.Parameter, ticket, request.RequestUri?.AbsoluteUri));
            return Reply(++probes switch
            {
                1 => """{"state":"waiting","position":2,"ahead":1}""",
                2 => """{"state":"waiting","position":1,"ahead":0}""",
                _ => """{"state":"assigned"}"""
            });
        });
        using var client = new OpenAiLlmClient(Url, handler, apiKey: "test-key", gateway: true);
        var slots = new SlotManager([], _ => client);
        slots.SyncGateway([(new ServerEndpoint
        {
            Id = "remote", BaseUrl = Url, GatewayManaged = true, MaxParallel = 1
        }, 1)]);
        var positions = new List<SlotWait?>();
        slots.QueueChanged += () =>
        {
            positions.Add(slots.QueueFor("agent"));
            if (positions[^1] is null) release.TrySetResult();
        };
        await Drain(slots.Resolve("remote", 0, "agent"), limit.Token);
        Assert.Equal(1, posts);
        Assert.Matches("^[0-9a-f]{32}$", id);
        Assert.Equal(3, probes);
        Assert.All(observed, x => Assert.Equal(("test-key", id, Url + "/queue"), x));
        Assert.Equal(new SlotWait?[] { new("remote", true, 2), new("remote", true, 1), null }, positions);
        Assert.Null(slots.QueueFor("agent"));
    }

    [Theory]
    [InlineData(404, "old")]
    [InlineData(200, "bad json")]
    [InlineData(200, """{"state":"waiting","position":2,"ahead":2}""")]
    [InlineData(200, """{"state":"waiting","position":0,"ahead":-1}""")]
    public async Task UnavailableOrInvalidQueueDoesNotFailOrReplayChat(int status, string body)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int posts = 0, probes = 0;
        using var handler = new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                await release.Task.WaitAsync(token);
                return Reply();
            }
            probes++;
            release.TrySetResult();
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        });
        using var client = new OpenAiLlmClient(Url, handler, gateway: true);
        var positions = new List<int?>();
        await Drain(client, limit.Token, Request() with { ReportGatewayPosition = positions.Add });
        Assert.Equal(1, posts);
        Assert.Equal(1, probes);
        Assert.DoesNotContain(positions, p => p.HasValue);
    }

    [Fact]
    public async Task CancellingQueuedChatClearsPositionAndCancelsPost()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var handler = new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Post) await Task.Delay(Timeout.Infinite, token);
            return Reply("""{"state":"waiting","position":1,"ahead":0}""");
        });
        using var client = new OpenAiLlmClient(Url, handler, gateway: true);
        var positions = new List<int?>();
        var request = Request() with { ReportGatewayPosition = p =>
        {
            positions.Add(p);
            if (p.HasValue) cancel.Cancel();
        }};
        // #120: POST уже отправлен (обработчик принял тело и ждёт), поэтому
        // отмена — неопределённый исход: UnknownGenerationException (паритет с
        // адресным маршрутом), а не сырой OCE. Позиция очереди гасится как прежде.
        var failure = await Assert.ThrowsAsync<UnknownGenerationException>(
            () => Drain(client, cancel.Token, request));
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.Equal(new int?[] { 1, null }, positions);
    }

    [Fact]
    public async Task LocalTimeoutRemovesPlaceAndPreservesCurrentLease()
    {
        var slots = new SlotManager([new ServerEndpoint
        {
            Id = "busy", BaseUrl = "http://local/v1", MaxParallel = 1
        }], _ => new ScriptedLlmClient(), slotWaitTimeout: TimeSpan.FromMilliseconds(250));
        var gate = slots.GetGate("busy")!;
        await gate.AcquireAsync(0);
        var events = new List<int?>();
        slots.QueueChanged += () => events.Add(slots.QueueFor("agent")?.Position);
        await Assert.ThrowsAsync<SlotWaitTimeoutException>(() => Drain(slots.Resolve("busy", 0, "agent"), default));
        Assert.Equal(new int?[] { 1, null }, events);
        Assert.Equal(1, gate.Active);
        gate.Release();
    }

    [Fact]
    public async Task SlowUploadCanEnterQueueAfterSeveralUnknownReplies()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int posts = 0, probes = 0;
        using var handler = new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                await release.Task.WaitAsync(token);
                return Reply();
            }
            return ++probes <= 3 ? Reply("""{"state":"unknown"}""")
                : Reply("""{"state":"waiting","position":2,"ahead":1}""");
        });
        using var client = new OpenAiLlmClient(Url, handler, gateway: true);
        var positions = new List<int?>();
        var request = Request() with { ReportGatewayPosition = position =>
        {
            positions.Add(position);
            if (position.HasValue) release.TrySetResult();
        }};
        await Drain(client, limit.Token, request);
        Assert.Equal(1, posts);
        Assert.Equal(4, probes);
        Assert.Equal(new int?[] { 2, null }, positions);
    }

    [Fact]
    public async Task FirstChatHeadersCancelOutstandingStatusRequest()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = false;
        using var handler = new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                await started.Task.WaitAsync(token);
                return Reply();
            }
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped = true; }
            throw new InvalidOperationException("GET should be cancelled");
        });
        using var client = new OpenAiLlmClient(Url, handler, gateway: true);
        await Drain(client, limit.Token, Request() with { ReportGatewayPosition = _ => { } });
        Assert.True(stopped);
        Assert.False(limit.IsCancellationRequested);
    }

    [Fact]
    public async Task DirectConnectionsNeverSendTicketOrProbe()
    {
        using var handler = new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.False(request.Headers.Contains(Header));
            return Task.FromResult(Reply());
        });
        using var client = new OpenAiLlmClient(Url, handler);
        var positions = new List<int?>();
        await Drain(client, default, Request() with { ReportGatewayPosition = positions.Add });
        Assert.Empty(positions);
    }
}
