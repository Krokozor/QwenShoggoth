using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;

namespace Shoggoth.Core.Tests;

public sealed class ModelProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qs-model-" + Guid.NewGuid().ToString("N"));
    private string FileName => Path.Combine(_dir, "model-profiles.json");
    private static ServerEndpoint Remote(string key = "test-key") => new()
    {
        Id = "gw-test", BaseUrl = "https://gateway.invalid/p/dGVzdA/v1", GatewayManaged = true,
        Model = "qwen", MaxParallel = 3, ContextLimit = 65536, ApiKey = key
    };

    [Fact]
    public void LocalSettingsSurviveRefreshAndRestartWithoutCopyingCredentials()
    {
        var profiles = new ModelProfiles(FileName);
        var slots = new SlotManager([], _ => new ScriptedLlmClient(), modelProfiles: profiles);
        slots.SyncGateway([(Remote(), 1)]);
        profiles.Save(slots.Endpoints.Single(), new ModelProfile { Name = "Локальный редактор", ContextLimit = 32768 });
        slots.SyncGateway([]);
        slots.SyncGateway([(Remote("changed-key"), 3)]);
        var current = slots.Endpoints.Single();
        Assert.Equal("Локальный редактор", profiles.Find(current)!.Name);
        Assert.Equal(65536, current.ContextLimit);
        Assert.Equal("qwen", current.Model);
        var disk = File.ReadAllText(FileName);
        Assert.DoesNotContain("test-key", disk);
        Assert.DoesNotContain("gateway.invalid", disk);
        var restored = new ModelProfiles(FileName);
        Assert.Equal(32768, restored.Find(current)!.ContextLimit);
        Assert.Null(restored.Find(new ServerEndpoint { Id = "other", BaseUrl = "http://other", Model = "qwen" }));
        current.Model = "another";
        Assert.Null(restored.Find(current));
        current.Model = "qwen";
        restored.Save(current, null);
        Assert.Null(new ModelProfiles(FileName).Find(current));
    }

    [Fact]
    public void InvalidSettingsCannotReplaceSavedProfileOrDamagedFile()
    {
        var profiles = new ModelProfiles(FileName);
        var endpoint = Remote();
        profiles.Save(endpoint, new ModelProfile { Name = "test" });
        Assert.Throws<ArgumentException>(() => profiles.Save(endpoint, new ModelProfile { TopP = 1.1 }));
        Assert.Throws<ArgumentException>(() => profiles.Save(endpoint, new ModelProfile { Temperature = double.NaN }));
        Assert.Throws<ArgumentException>(() => profiles.Save(endpoint, new ModelProfile { MaxTokens = 0 }));
        Assert.Throws<ArgumentException>(() => profiles.Save(endpoint, new ModelProfile { ContextLimit = 100000 }));
        Assert.Equal("test", new ModelProfiles(FileName).Find(endpoint)!.Name);
        File.WriteAllText(FileName, "{");
        var broken = new ModelProfiles(FileName);
        Assert.NotNull(broken.LoadError);
        Assert.Throws<InvalidOperationException>(() => broken.Save(endpoint, null));
        Assert.Equal("{", File.ReadAllText(FileName));
    }

    [Fact]
    public async Task GenerationUsesSelectedModelAcrossHotSwitchAndPreservesRoleDefaults()
    {
        var a = new ServerEndpoint { Id = "one", BaseUrl = "http://one/v1", Model = "same" };
        var b = new ServerEndpoint { Id = "two", BaseUrl = "http://two/v1", Model = "same", OutputLimit = 1200 };
        var llm = new ScriptedLlmClient().EnqueueText("a").EnqueueText("b").EnqueueText("c");
        var slots = new SlotManager([a, b], _ => llm);
        slots.ModelProfiles.Save(a, new ModelProfile { Name = "Alias", Temperature = 0, MaxTokens = 8192, TopK = 30 });
        slots.ModelProfiles.Save(b, new ModelProfile { MaxTokens = 1200, MinP = 0.1 });
        b.OutputLimit = 800;
        IReadOnlyList<string>? pin = [a.Id];
        var turn = new MigratingTurnClient(slots, slots.AcquireTurnLeaseFromPreference(pin, 0), () => pin, 0, null);
        var request = new LlmRequest { Messages = [], Temperature = 0.7, MaxTokens = 512, TopP = 0.9 };
        try
        {
            await foreach (var _ in turn.StreamAsync(request)) { }
            pin = [b.Id];
            await foreach (var _ in turn.StreamAsync(request)) { }
            slots.ModelProfiles.Save(b, null);
            await foreach (var _ in turn.StreamAsync(request)) { }
        }
        finally { turn.CurrentLease.Release(); }
        var first = llm.Requests[0];
        Assert.Equal("same", first.Model);
        Assert.Equal(8192, first.MaxTokens);
        // Цепочка «агент → профиль → сервер»: температура задана на уровне
        // запроса (агент/профиль), серверный профиль её НЕ перебивает;
        // TopK в запросе не задан — берётся с сервера.
        Assert.Equal(0.7, first.Temperature);
        Assert.Equal(30, first.TopK);
        Assert.Equal(0.9, first.TopP);
        Assert.Null(llm.Requests[1].TopK);
        Assert.Equal(0.7, llm.Requests[1].Temperature);
        Assert.Equal(0.1, llm.Requests[1].MinP);
        Assert.Equal(800, llm.Requests[1].MaxTokens);
        Assert.Equal(512, llm.Requests[2].MaxTokens);
        Assert.Null(llm.Requests[2].MinP);
        Assert.Equal(512, request.MaxTokens);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
