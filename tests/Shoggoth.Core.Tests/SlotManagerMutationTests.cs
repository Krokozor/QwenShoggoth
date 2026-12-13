using Shoggoth.Core.Llm;
using Shoggoth.Core.Slots;
using Xunit;

namespace Shoggoth.Core.Tests;

public class SlotManagerMutationTests
{
    private static SlotManager CreateManager(params ServerEndpoint[] endpoints) =>
        new(endpoints, _ => new StubLlmClient());

    private static ServerEndpoint Endpoint(string id, string url = "http://stub/v1") =>
        new() { Id = id, BaseUrl = url };

    [Fact]
    public void AddEndpoint_MakesItResolvable()
    {
        var manager = CreateManager();
        manager.AddEndpoint(Endpoint("a"));

        Assert.Equal("a", manager.ResolveEndpoint(null).Id);
        Assert.Contains(manager.Endpoints, e => e.Id == "a");
    }

    [Fact]
    public void AddDuplicate_Throws()
    {
        var manager = CreateManager(Endpoint("a"));

        Assert.Throws<InvalidOperationException>(() => manager.AddEndpoint(Endpoint("a")));
    }

    [Fact]
    public void RemoveEndpoint_DropsIt()
    {
        var manager = CreateManager(Endpoint("a"), Endpoint("b"));

        Assert.True(manager.RemoveEndpoint("a"));
        Assert.False(manager.RemoveEndpoint("a"));
        Assert.Equal("b", manager.ResolveEndpoint(null).Id);
    }

    [Fact]
    public void RemoveAllEndpoints_ResolveThrows()
    {
        var manager = CreateManager(Endpoint("a"));
        manager.RemoveEndpoint("a");

        Assert.Throws<InvalidOperationException>(() => manager.ResolveEndpoint(null));
    }

    [Fact]
    public void UpdateEndpoint_ChangesParams_KeepsHealth()
    {
        var manager = CreateManager(Endpoint("a"));
        manager.ReportFailure("a");
        Assert.Equal(EndpointState.Up, manager.GetState("a")); // 1 отказ < порога 3

        Assert.True(manager.UpdateEndpoint("a", "http://new/v1", "model-x", 8, 5));

        var endpoint = Assert.Single(manager.Endpoints, e => e.Id == "a");
        Assert.Equal("http://new/v1", endpoint.BaseUrl);
        Assert.Equal("model-x", endpoint.Model);
        Assert.Equal(8, endpoint.MaxParallel);
        Assert.Equal(5, endpoint.Priority);

        // Здоровье сохранено (ключ — id, объект заменён).
        Assert.Equal(EndpointState.Up, manager.GetState("a"));
    }

    [Fact]
    public void UpdateUnknown_ReturnsFalse()
    {
        var manager = CreateManager();

        Assert.False(manager.UpdateEndpoint("nope", "http://x/v1", "", 1, 0));
    }

    [Fact]
    public void UpdateEndpoint_KeepsVision()
    {
        // Регрессия: объект endpoint'а заменяется целиком — правка модели/URL
        // без явного vision (null) не должна сбрасывать зрение.
        var manager = CreateManager(
            new ServerEndpoint { Id = "v", BaseUrl = "http://v/v1", Vision = true });

        Assert.True(manager.UpdateEndpoint("v", "http://v/v2", "m", 4, 0));

        Assert.True(Assert.Single(manager.Endpoints, e => e.Id == "v").Vision);
    }

    [Fact]
    public void UpdateEndpoint_ChangesVision()
    {
        // Зрение редактируется из UI-формы: явное значение перезаписывает старое
        // (в обе стороны — и включение, и выключение).
        var manager = CreateManager(
            new ServerEndpoint { Id = "v", BaseUrl = "http://v/v1", Vision = false });

        Assert.True(manager.UpdateEndpoint("v", "http://v/v1", "m", 4, 0, vision: true));
        Assert.True(Assert.Single(manager.Endpoints, e => e.Id == "v").Vision);

        Assert.True(manager.UpdateEndpoint("v", "http://v/v1", "m", 4, 0, vision: false));
        Assert.False(Assert.Single(manager.Endpoints, e => e.Id == "v").Vision);
    }

    [Fact]
    public void UpdateEndpoint_ApiKeyChanged_EvictsClientCache()
    {
        // Аудит: смена ApiKey при том же BaseUrl должна вытеснять кэш клиентов —
        // иначе старый клиент с протухшим ключом переиспользуется ветою.
        var evicted = new List<string>();
        var manager = new SlotManager(
            [Endpoint("a")],
            _ => new StubLlmClient(),
            onClientEvict: evicted.Add);

        Assert.True(manager.UpdateEndpoint("a", "http://stub/v1", "m", 4, 0, 0, 0, "new-key"));

        Assert.Equal(["http://stub/v1"], evicted);
    }

    [Fact]
    public void UpdateEndpoint_SameApiKey_NoEviction()
    {
        var evicted = new List<string>();
        var manager = new SlotManager(
            [new ServerEndpoint { Id = "a", BaseUrl = "http://stub/v1", ApiKey = "k" }],
            _ => new StubLlmClient(),
            onClientEvict: evicted.Add);

        // Тот же URL и тот же ключ — менять нечего, кэш не трогаем.
        Assert.True(manager.UpdateEndpoint("a", "http://stub/v1", "m2", 4, 0, 0, 0, "k"));
        Assert.Empty(evicted);
    }

    [Fact]
    public void RenameEndpoint_ChangesId_KeepsHealthAndGate()
    {
        var manager = CreateManager(Endpoint("old"));
        manager.ReportFailure("old");
        Assert.Equal(EndpointState.Up, manager.GetState("old")); // 1 отказ < порога 3

        Assert.True(manager.RenameEndpoint("old", "new"));

        var endpoint = Assert.Single(manager.Endpoints);
        Assert.Equal("new", endpoint.Id);
        Assert.Equal("http://stub/v1", endpoint.BaseUrl);

        // Здоровье переехало под новый ключ (состояние сохранено).
        Assert.Equal(EndpointState.Up, manager.GetState("new"));
        Assert.Null(manager.GetGate("old"));
        Assert.NotNull(manager.GetGate("new"));
    }

    [Fact]
    public void RenameEndpoint_KeepsOtherFields()
    {
        var manager = CreateManager(new ServerEndpoint
        {
            Id = "old",
            BaseUrl = "http://stub/v1",
            Model = "m1",
            MaxParallel = 7,
            Priority = 3,
            ContextLimit = 1000,
            OutputLimit = 200,
            ApiKey = "k",
            Vision = true,
        });

        Assert.True(manager.RenameEndpoint("old", "new"));

        var endpoint = Assert.Single(manager.Endpoints);
        Assert.Equal("m1", endpoint.Model);
        Assert.Equal(7, endpoint.MaxParallel);
        Assert.Equal(3, endpoint.Priority);
        Assert.Equal(1000, endpoint.ContextLimit);
        Assert.Equal(200, endpoint.OutputLimit);
        Assert.Equal("k", endpoint.ApiKey);
        Assert.True(endpoint.Vision);
    }

    [Fact]
    public void RenameEndpoint_UnknownOrTaken_ReturnsFalse()
    {
        var manager = CreateManager(Endpoint("a"), Endpoint("b"));

        Assert.False(manager.RenameEndpoint("nope", "c")); // нет такого
        Assert.False(manager.RenameEndpoint("a", "b"));    // новый Id занят
        Assert.Contains(manager.Endpoints, e => e.Id == "a");
    }

    [Fact]
    public void RenameEndpoint_KeepsEnabledFlag()
    {
        var manager = CreateManager(Endpoint("a"));
        manager.SetEnabled("a", false);

        Assert.True(manager.RenameEndpoint("a", "b"));

        // Флаг «выключен» переехал вместе с endpoint'ом.
        Assert.True(manager.IsEndpointDisabled("b"));
    }

    private sealed class StubLlmClient : ILlmClient
    {
        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Стаб для мутационных тестов — стримы не нужны.");
    }
}