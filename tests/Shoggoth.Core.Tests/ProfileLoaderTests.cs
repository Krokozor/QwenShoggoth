using System.Reflection;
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
    public void BuildActivity_IsOptInPerProfile()
    {
        ProfileLoader.EnsureDefaults(_root);
        Assert.All(ProfileLoader.Load(_root), profile => Assert.False(profile.TrackBuildActivity));
        ProfileStore.Save(_root, new AgentProfile { Id = "builder", TrackBuildActivity = true });
        Assert.True(ProfileLoader.Load(_root).Single(p => p.Id == "builder").TrackBuildActivity);
    }

    [Fact]
    public void Load_ReadsDefaultProfiles()
    {
        ProfileLoader.EnsureDefaults(_root);

        var profiles = ProfileLoader.Load(_root);

        Assert.Equal(3, profiles.Count);
        Assert.Contains(profiles, p => p.Id == "director");
        Assert.Contains(profiles, p => p.Id == "manager");
        var worker = profiles.Single(p => p.Id == "worker");
        // воркер не управляет канбаном/агентами (V1-тулз сноса нет — проверяем V2)
        Assert.Contains("create_task", worker.DeniedTools);
        Assert.Contains("spawn_agent", worker.DeniedTools);
        Assert.NotEmpty(worker.ResultContract);

        // Иерархия ролей спавна (DESIGN §4.6): роли зашиты в дефолтные профили.
        Assert.Equal(Agents.AgentRole.Director, profiles.Single(p => p.Id == "director").EffectiveRole);
        Assert.Equal(Agents.AgentRole.Manager, profiles.Single(p => p.Id == "manager").EffectiveRole);
        Assert.Equal(Agents.AgentRole.Worker, worker.EffectiveRole);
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
    public void Load_StaleToolNames_WarnsWithMapping()
    {
        // Старый профиль (создан до переименования _v2, 3526003): мёртвые имена
        // тулз в промпте и deniedTools. Load файл НЕ перезаписывает — уведомляет
        // маппингом старое→новое (#128); мигрирует директор-агент или кнопка
        // «восстановить дефолт».
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, "director.json"),
            """{"id":"director","name":"Директор","systemPrompt":"use create_task_v2 and my_task_v2","deniedTools":["create_task_v2"]}""");

        var warnings = new List<string>();
        var profiles = ProfileLoader.Load(_root, warnings.Add);

        Assert.Single(profiles);
        Assert.Single(warnings);
        Assert.Contains("create_task_v2 → create_task", warnings[0]);
        Assert.Contains("my_task_v2 → my_task", warnings[0]);
    }

    [Fact]
    public void Load_CurrentToolNames_NoWarning()
    {
        // Дефолтные профили используют актуальные имена — предупреждений нет.
        ProfileLoader.EnsureDefaults(_root);

        var warnings = new List<string>();
        ProfileLoader.Load(_root, warnings.Add);

        Assert.Empty(warnings);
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