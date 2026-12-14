using System.Reflection;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Profiles;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ProfileLoaderTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_profiles_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void EnsureDefaults_CreatesDefaultProfiles()
    {
        ProfileLoader.EnsureDefaults(_root);

        Assert.True(File.Exists(Path.Combine(_root, "director.json")));
        Assert.True(File.Exists(Path.Combine(_root, "manager.json")));
        Assert.True(File.Exists(Path.Combine(_root, "worker.json")));
    }

    [Fact]
    public void Load_ReadsDefaultProfiles()
    {
        ProfileLoader.EnsureDefaults(_root);

        var profiles = ProfileLoader.Load(_root);

        Assert.Equal(3, profiles.Count);
        Assert.All(profiles, profile => Assert.Equal(-1, profile.Limits.MaxIterationsPerTurn));
        Assert.Contains(profiles, p => p.Id == "director");
        Assert.Contains(profiles, p => p.Id == "manager");
        var worker = profiles.Single(p => p.Id == "worker");
        // воркер не управляет канбаном/агентами
        Assert.Contains("create_task", worker.DeniedTools);
        Assert.Contains("spawn_agent", worker.DeniedTools);
        Assert.NotEmpty(worker.ResultContract);

        // Иерархия ролей спавна (DESIGN §4.6): роли зашиты в дефолтные профили.
        Assert.Equal(Agents.AgentRole.Director, profiles.Single(p => p.Id == "director").EffectiveRole);
        Assert.Equal(Agents.AgentRole.Manager, profiles.Single(p => p.Id == "manager").EffectiveRole);
        Assert.Equal(Agents.AgentRole.Worker, worker.EffectiveRole);
    }

    [Fact]
    public void Load_CustomProfileWithoutLimit_HasUnlimitedIterations()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, "custom.json"),
            """{"id":"custom","limits":{"maxTokens":1024}}""");

        var profile = Assert.Single(ProfileLoader.Load(_root));

        Assert.Equal(-1, profile.Limits.MaxIterationsPerTurn);
        Assert.Equal(1024, profile.Limits.MaxTokens);
    }

    [Theory]
    [InlineData("director", 300)]
    [InlineData("manager", 250)]
    [InlineData("worker", 200)]
    [InlineData("custom", 37)]
    public void Load_IgnoresLegacyMaxTurnsWithoutRewritingProfile(string id, int maxTurns)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"{id}.json");
        var json = JsonSerializer.Serialize(new { id, limits = new { maxTurns, maxTokens = 1024, maxEmptyRerolls = 5 } });
        File.WriteAllText(path, json);

        ProfileLoader.EnsureDefaults(_root);
        var profile = Assert.Single(ProfileLoader.Load(_root), p => p.Id == id);

        Assert.Equal(-1, profile.Limits.MaxIterationsPerTurn);
        Assert.Equal(1024, profile.Limits.MaxTokens);
        Assert.Equal(5, profile.Limits.MaxEmptyRerolls);
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void Load_ExplicitIterationLimitWinsOverLegacyMaxTurns()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, "worker.json"),
            """{"id":"worker","limits":{"maxIterationsPerTurn":17,"maxTurns":200}}""");

        var profile = Assert.Single(ProfileLoader.Load(_root));

        Assert.Equal(17, profile.Limits.MaxIterationsPerTurn);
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

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void Load_InvalidIterationLimit_SkipsOnlyInvalidProfileWithWarning(int value)
    {
        ProfileLoader.EnsureDefaults(_root);
        File.WriteAllText(Path.Combine(_root, "custom.json"),
            JsonSerializer.Serialize(new { id = "custom", limits = new { maxIterationsPerTurn = value } }));
        var warnings = new List<string>();

        var profiles = ProfileLoader.Load(_root, warnings.Add);

        Assert.Equal(3, profiles.Count);
        Assert.DoesNotContain(profiles, profile => profile.Id == "custom");
        var warning = Assert.Single(warnings);
        Assert.Contains("custom.json", warning);
        Assert.Contains("maxIterationsPerTurn", warning);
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

    [Fact]
    public void Load_ProfileWithColor_RoundTrips()
    {
        // CHAT_STYLE_EDGES (волна 3): цвет профиля переживает round-trip
        // файла (рамка сообщений, шапка ноды, карточка — «директор одним
        // цветом, воркеры другим»).
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, "colored.json"),
            """{"id":"colored","name":"Colored","color":"#A1B2C3"}""");

        var profiles = ProfileLoader.Load(_root);

        Assert.Equal("#A1B2C3", profiles.Single(p => p.Id == "colored").Color);
    }

    [Fact]
    public void Load_ProfileWithoutColor_Null()
    {
        // Старые профили (поля не было) — null, UI использует фолбэк-цвет роли.
        ProfileLoader.EnsureDefaults(_root);

        var profiles = ProfileLoader.Load(_root);

        Assert.All(profiles, p => Assert.Null(p.Color));
    }

    [Fact]
    public void DefaultProfiles_ToolNames_AreRegisteredInToolNames()
    {
        // Drift-guard: имена тулз в дефолтных JSON-профилях (сырой шаблон —
        // константы ToolNames туда не подставить) обязаны существовать в
        // реестре ToolNames. Иначе переименование тулзы тихо оставит в
        // профиле мёртвое имя (запрет не сработает) или потеряет запрет.
        ProfileLoader.EnsureDefaults(_root);

        var known = typeof(ToolNames)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => f.GetRawConstantValue() as string)
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal);

        var profiles = ProfileLoader.Load(_root);
        Assert.NotEmpty(profiles);
        foreach (var profile in profiles)
        {
            Assert.All(profile.AllowedTools, name => Assert.Contains(name, known));
            Assert.All(profile.DeniedTools, name => Assert.Contains(name, known));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}