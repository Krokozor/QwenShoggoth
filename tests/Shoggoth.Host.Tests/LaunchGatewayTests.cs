using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Shoggoth.Host.Previews;

namespace Shoggoth.Host.Tests;

public sealed class LaunchGatewayTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-queue-");
    private LaunchGateway _gateway = null!;
    private readonly LaunchKey _first = new("one", "T-1", "a");
    private readonly LaunchKey _second = new("two", "T-1", "b");

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        if (_gateway != null) await _gateway.StopAsync(CancellationToken.None);
        _root.Delete(true);
    }

    private async Task Start(LaunchMode mode, int preferredPort = 0)
    {
        _gateway = new LaunchGateway(new LaunchOptions { Mode = mode, Parallelism = 2, PreferredPort = preferredPort },
            Path.Combine(_root.FullName, "runs"));
        await _gateway.StartAsync(CancellationToken.None);
    }

    private void Queue(LaunchKey key)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, key.Project)).FullName;
        _gateway.Enqueue(key, new LaunchRecipe
        {
            Command = ["dotnet", Path.Combine(AppContext.BaseDirectory, "Shoggoth.Host.dll")]
        }, _ => Task.FromResult(dir));
    }

    private async Task<LaunchState> Wait(LaunchKey key, LaunchPhase phase)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (!limit.IsCancellationRequested)
        {
            var state = _gateway.Get(key)!;
            Assert.True(state.Phase != LaunchPhase.Failed, state.Detail);
            if (state.Phase == phase) return state;
            await Task.Delay(100);
        }
        throw new TimeoutException($"{key}: {_gateway.Get(key)}");
    }

    [Theory]
    [InlineData(LaunchMode.SerialBuilds, LaunchPhase.Queued)]
    [InlineData(LaunchMode.Parallel, LaunchPhase.Starting)]
    public async Task ModeControlsStartupAndFailureReleasesTheSlot(LaunchMode mode, LaunchPhase next)
    {
        await Start(mode);
        var hold = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recipe = new LaunchRecipe { Service = false, Command = ["dotnet", "--version"] };
        _gateway.Enqueue(_first, recipe, ct => hold.Task.WaitAsync(ct));
        _gateway.Enqueue(_second, recipe, _ => Task.FromResult(_root.FullName));
        Assert.Equal(next, _gateway.Get(_second)!.Phase);
        hold.SetException(new IOException("Build unavailable"));
        await Wait(_second, LaunchPhase.Stopped);
        Assert.Equal(LaunchPhase.Failed, _gateway.Get(_first)!.Phase);
        _gateway.SetMode(LaunchMode.Serial);
        Assert.Equal(LaunchMode.Serial, _gateway.Mode);
    }

    [Fact]
    public async Task Restart_ObservesTheVerifiedServiceWithoutKillingIt()
    {
        await Start(LaunchMode.Serial);
        Queue(_first);
        var live = await Wait(_first, LaunchPhase.Ready);
        var observer = new LaunchGateway(new LaunchOptions(), Path.Combine(_root.FullName, "runs"));
        await observer.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 50 && observer.Get(_first)?.Url == null; i++) await Task.Delay(100);
            Assert.Equal(live.Url, observer.Get(_first)?.Url);
            Assert.True(observer.Get(_first)?.Recovered);
            observer.Cancel(_first);
            Assert.Equal(LaunchPhase.Ready, observer.Get(_first)!.Phase);
        }
        finally { await observer.StopAsync(CancellationToken.None); }
        using var client = new HttpClient();
        Assert.Contains("previewId", await client.GetStringAsync(live.Url + "/health"));
    }

    [Fact]
    public void InvalidLaunchFile_DisablesOnlyTheGateway()
    {
        var config = Path.Combine(_root.FullName, "launch.json");
        File.WriteAllText(config, """{"mode":"Parallel","parallelism":0,"projects":{"p":{"repo":"x","command":["dotnet"]}}}""");
        var warnings = new List<string>();
        var loaded = LaunchOptions.Load(config, warnings.Add);
        Assert.Empty(loaded.Projects);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task Serial_WaitsForExitAcrossProjectsAndSkipsCancelledEntries()
    {
        await Start(LaunchMode.Serial);
        Queue(_first);
        var cancelled = new LaunchKey("one", "T-2", "c");
        Queue(cancelled);
        Queue(_second);
        Assert.Throws<InvalidOperationException>(() => Queue(_first));
        _gateway.Cancel(cancelled);
        await Wait(_first, LaunchPhase.Ready);
        Assert.Equal(LaunchPhase.Queued, _gateway.Get(_second)!.Phase);
        _gateway.Cancel(_first);
        await Wait(_second, LaunchPhase.Ready);
        Assert.Equal(LaunchPhase.Stopped, _gateway.Get(cancelled)!.Phase);
        Assert.Equal(LaunchPhase.Stopped, _gateway.Get(_first)!.Phase);
    }

    [Theory]
    [InlineData(LaunchMode.Parallel)]
    [InlineData(LaunchMode.SerialBuilds)]
    public async Task TwoHosts_UseDifferentPortsAndBoardData(LaunchMode mode)
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var busy = ((IPEndPoint)occupied.LocalEndpoint).Port;
        await Start(mode, busy);
        Queue(_first);
        Queue(_second);
        var a = await Wait(_first, LaunchPhase.Ready);
        var b = await Wait(_second, LaunchPhase.Ready);
        Assert.NotEqual(a.Url, b.Url);
        Assert.NotEqual(busy, new Uri(a.Url!).Port);
        using var client = new HttpClient();
        foreach (var (url, title) in new[] { (a.Url, "Alpha"), (b.Url, "Beta") })
        {
            var response = await client.PostAsJsonAsync(url + "/api/board", new { title });
            response.EnsureSuccessStatusCode();
        }
        var firstBoard = await client.GetStringAsync(a.Url + "/api/board");
        Assert.Contains("Alpha", firstBoard);
        Assert.DoesNotContain("Beta", firstBoard);
        Assert.DoesNotContain("Alpha", await client.GetStringAsync(b.Url + "/api/board"));
    }
}
