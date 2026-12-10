using Shoggoth.Infrastructure.Profiles;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ProfileLoaderTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_profiles_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void EnsureDefaults_CreatesDirectorAndWorker()
    {
        ProfileLoader.EnsureDefaults(_root);

        Assert.True(File.Exists(Path.Combine(_root, "director.json")));
        Assert.True(File.Exists(Path.Combine(_root, "worker.json")));
    }

    [Fact]
    public void Load_ReadsDefaultProfiles()
    {
        ProfileLoader.EnsureDefaults(_root);

        var profiles = ProfileLoader.Load(_root);

        Assert.Equal(2, profiles.Count);
        Assert.Contains(profiles, p => p.Id == "director");
        var worker = profiles.Single(p => p.Id == "worker");
        // воркер не управляет канбаном/агентами
        Assert.Contains("create_task", worker.DeniedTools);
        Assert.Contains("spawn_agent", worker.DeniedTools);
        Assert.NotEmpty(worker.ResultContract);
    }

    [Fact]
    public void Load_CorruptFile_SkippedWithWarning()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "broken.json"), "{not json");

        var warnings = new List<string>();
        var profiles = ProfileLoader.Load(_root, warnings.Add);

        Assert.Empty(profiles);
        Assert.Single(warnings);
    }

    [Fact]
    public void EnsureDefaults_DoesNotOverwrite()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, "director.json"),
            """{"id":"director","name":"Мой директор"}""");

        ProfileLoader.EnsureDefaults(_root);

        var profiles = ProfileLoader.Load(_root);
        Assert.Equal("Мой директор", profiles.Single(p => p.Id == "director").Name);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}