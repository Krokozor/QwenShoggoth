using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// UiPrefs: личные настройки UI (localStorage этого браузера). Политика та же,
/// что у конфигов хоста: пустой/битый JSON → дефолты, а не падение. Отдельная
/// проверка — имена полей сериализации: их читает workspace.js
/// (ignoreReducedMotion), расхождение молча сломало бы оверрайд анимаций.
/// </summary>
public class UiPrefsTests
{
    // — Parse: дефолты —

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_NullOrEmpty_Defaults(string? json)
    {
        var prefs = UiPrefs.Parse(json);
        Assert.True(prefs.ShowSignatures);
        Assert.False(prefs.IgnoreReducedMotion);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"ShowSignatures":"да"}""")] // не-bool → JsonException
    public void Parse_BrokenJson_Defaults(string json)
    {
        var prefs = UiPrefs.Parse(json);
        Assert.True(prefs.ShowSignatures);
        Assert.False(prefs.IgnoreReducedMotion);
    }

    [Fact]
    public void Parse_PartialJson_MissingFields_Default()
    {
        // Запись старого формата (до IgnoreReducedMotion) — поле по дефолту.
        var prefs = UiPrefs.Parse("""{"ShowSignatures":false}""");
        Assert.False(prefs.ShowSignatures);
        Assert.False(prefs.IgnoreReducedMotion);
    }

    // — Round-trip —

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RoundTrip_Preserves_BothFields(bool showSignatures, bool ignoreReducedMotion)
    {
        var original = new UiPrefs.Prefs
        {
            ShowSignatures = showSignatures,
            IgnoreReducedMotion = ignoreReducedMotion,
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(original.ShowSignatures, parsed.ShowSignatures);
        Assert.Equal(original.IgnoreReducedMotion, parsed.IgnoreReducedMotion);
    }

    // — Контракт с workspace.js —

    [Fact]
    public void Serialize_FieldNames_MatchJsReader()
    {
        // workspace.js читает p.IgnoreReducedMotion из этого же ключа
        // (UI_PREFS_KEY). Имена полей — PascalCase как свойства C#; если
        // когда-нибудь появится camelCase-политика, JS-ридер надо править.
        var json = UiPrefs.Serialize(new UiPrefs.Prefs { IgnoreReducedMotion = true });
        Assert.Contains("\"IgnoreReducedMotion\":true", json);
        Assert.Contains("\"ShowSignatures\":true", json);
    }
}