using Shoggoth.Core.Agents;
using Shoggoth.Core.Git;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Profiles;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ConfigStoresTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), $"shoggoth-cfg-{Guid.NewGuid():N}");

    public ConfigStoresTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public void ServerStore_RoundTrip()
    {
        var path = Path.Combine(_dir, "servers.json");
        var endpoints = new List<ServerEndpoint>
        {
            new()
            {
                Id = "main",
                BaseUrl = "http://localhost:8000/v1",
                Model = "qwen3",
                MaxParallel = 4,
                Priority = 10,
            },
            new() { Id = "backup", BaseUrl = "http://localhost:8001/v1" },
        };

        ServerConfigStore.Save(path, endpoints);
        var loaded = ServerConfigStore.Load(path);

        Assert.Equal(2, loaded.Count);
        Assert.Equal("main", loaded[0].Id);
        Assert.Equal("qwen3", loaded[0].Model);
        Assert.Equal(10, loaded[0].Priority);
        Assert.Equal("backup", loaded[1].Id);
    }

    [Fact]
    public void ServerStore_CorruptFile_EmptyWithWarning()
    {
        var path = Path.Combine(_dir, "servers.json");
        File.WriteAllText(path, "{ broken");

        string? warning = null;
        var loaded = ServerConfigStore.Load(path, w => warning = w);

        Assert.Empty(loaded);
        Assert.NotNull(warning);
    }

    [Fact]
    public void ServerStore_MissingFile_Empty()
    {
        Assert.Empty(ServerConfigStore.Load(Path.Combine(_dir, "nope.json")));
    }

    [Fact]
    public void RepoConfig_RoundTrip()
    {
        var path = Path.Combine(_dir, "repos.json");
        var repos = new List<RepoConfig>
        {
            new() { Name = "main", Path = "V:/repo", BaseBranch = "master" },
        };

        RepoConfigLoader.Save(path, repos);
        var loaded = RepoConfigLoader.Load(path);

        Assert.Single(loaded);
        Assert.Equal("main", loaded[0].Name);
        Assert.Equal("master", loaded[0].BaseBranch);
    }

    [Fact]
    public void ProfileStore_SaveLoadDelete()
    {
        var profile = new AgentProfile
        {
            Id = "tester",
            Name = "Тестер",
            SystemPrompt = "prompt",
            AllowedTools = ["read_file"],
            DeniedTools = ["rebuild_harness"],
            Limits = new AgentLimits { MaxTurns = 42 },
        };

        ProfileStore.Save(_dir, profile);
        Assert.True(File.Exists(ProfileStore.PathFor(_dir, "tester")));

        var loaded = ProfileLoader.Load(_dir);
        var found = Assert.Single(loaded, p => p.Id == "tester");
        Assert.Equal("Тестер", found.Name);
        Assert.Equal(new[] { "read_file" }, found.AllowedTools);
        Assert.Equal(42, found.Limits.MaxTurns);

        Assert.True(ProfileStore.Delete(_dir, "tester"));
        Assert.False(ProfileStore.Delete(_dir, "tester"));
        Assert.DoesNotContain(ProfileLoader.Load(_dir), p => p.Id == "tester");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* best effort */ }
    }
}