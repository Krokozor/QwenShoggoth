using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Отображение сервера (локальный оверрайд имени + опциональная модель) и его
/// отражение в справке директора: юзер и директор видят одну и ту же картину.
/// </summary>
public sealed class ServerDisplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qs-sd-" + Guid.NewGuid().ToString("N"));

    private static ServerEndpoint Endpoint(string id, string model = "") => new()
    {
        Id = id, BaseUrl = "http://" + id + "/v1", Model = model
    };

    [Fact]
    public void Name_PrefersLocalOverride_FallsBackToId()
    {
        var e = Endpoint("gw-1");
        Assert.Equal("gw-1", ServerDisplay.Name(e, null));
        Assert.Equal("gw-1", ServerDisplay.Name(e, new ModelProfile()));
        Assert.Equal("Мой сервер", ServerDisplay.Name(e, new ModelProfile { Name = "Мой сервер" }));
        Assert.Equal("gw-1", ServerDisplay.Name(e, new ModelProfile { Name = "   " }));
    }

    [Fact]
    public void Label_ShowsModelOnlyWhenEnabled()
    {
        var e = Endpoint("gw-1", "qwen4");
        // Выключено (дефолт) — только имя, модель не показываем.
        Assert.Equal("gw-1", ServerDisplay.Label(e, new ModelProfile()));
        Assert.Equal("Мой", ServerDisplay.Label(e, new ModelProfile { Name = "Мой" }));
        // Включено — имя + модель через «·».
        Assert.Equal("Мой · qwen4", ServerDisplay.Label(e, new ModelProfile { Name = "Мой", ShowModelInfo = true }));
        Assert.Equal("gw-1 · qwen4", ServerDisplay.Label(e, new ModelProfile { ShowModelInfo = true }));
    }

    [Fact]
    public void Label_SkipsModelWhenEmptyOrSameAsName()
    {
        Assert.Equal("qwen4", ServerDisplay.Label(Endpoint("qwen4", "qwen4"), new ModelProfile { ShowModelInfo = true }));
        Assert.Equal("srv", ServerDisplay.Label(Endpoint("srv", ""), new ModelProfile { ShowModelInfo = true }));
    }

    [Fact]
    public void VisibleModel_NullUnlessEnabledAndDistinct()
    {
        var e = Endpoint("gw-1", "qwen4");
        Assert.Null(ServerDisplay.VisibleModel(e, null));                                                   // нет профиля
        Assert.Null(ServerDisplay.VisibleModel(e, new ModelProfile()));                                     // показ выключен
        Assert.Null(ServerDisplay.VisibleModel(e, new ModelProfile { Name = "qwen4" }));                    // модель == имени
        Assert.Null(ServerDisplay.VisibleModel(Endpoint("srv", ""), new ModelProfile { ShowModelInfo = true })); // модель пуста
        Assert.Equal("qwen4", ServerDisplay.VisibleModel(e, new ModelProfile { Name = "Мой", ShowModelInfo = true }));
    }

    [Fact]
    public void ShowModelInfo_PersistsAcrossReload()
    {
        var file = Path.Combine(_dir, "model-profiles.json");
        var profiles = new ModelProfiles(file);
        var e = Endpoint("gw-1", "qwen4");
        profiles.Save(e, new ModelProfile { Name = "Мой", ShowModelInfo = true });

        var reloaded = new ModelProfiles(file);
        Assert.True(reloaded.Find(e)!.ShowModelInfo);
    }

    [Fact]
    public void DirectorNote_IncludesModelOnlyWhenShowModelInfo()
    {
        var file = Path.Combine(_dir, "director-note.json");
        var profiles = new ModelProfiles(file);
        var hidden = Endpoint("srv-a", "alpha-model");
        var shown = Endpoint("srv-b", "beta-model");
        var slots = new SlotManager([hidden, shown], _ => new ScriptedLlmClient(), modelProfiles: profiles);
        profiles.Save(hidden, new ModelProfile { Name = "Альфа", ShowModelInfo = false });
        profiles.Save(shown, new ModelProfile { Name = "Бета", ShowModelInfo = true });

        var note = profiles.DirectorNote(slots);

        Assert.NotNull(note);
        Assert.Contains("Альфа", note);
        Assert.DoesNotContain("alpha-model", note); // ShowModelInfo выключен — модель директору не светим
        Assert.Contains("Бета", note);
        Assert.Contains("beta-model", note);        // ShowModelInfo включён — модель видна
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}