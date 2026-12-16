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
        Assert.False(prefs.HideToolMessages);
        Assert.False(prefs.IgnoreReducedMotion);
        Assert.Equal(48, prefs.AttentionStickerSize);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"ShowSignatures":"да"}""")] // не-bool → JsonException
    public void Parse_BrokenJson_Defaults(string json)
    {
        var prefs = UiPrefs.Parse(json);
        Assert.True(prefs.ShowSignatures);
        Assert.False(prefs.HideToolMessages);
        Assert.False(prefs.IgnoreReducedMotion);
        Assert.Equal(48, prefs.AttentionStickerSize);
    }

    [Fact]
    public void Parse_PartialJson_MissingFields_Default()
    {
        // Запись старого формата (до IgnoreReducedMotion) — поле по дефолту.
        var prefs = UiPrefs.Parse("""{"ShowSignatures":false}""");
        Assert.False(prefs.ShowSignatures);
        Assert.False(prefs.HideToolMessages);
        Assert.False(prefs.IgnoreReducedMotion);
        Assert.Equal(48, prefs.AttentionStickerSize);
    }

    // — Round-trip —

    [Theory]
    [InlineData(true, true, true, 48)]
    [InlineData(false, false, false, 48)]
    [InlineData(true, false, false, 24)]
    [InlineData(false, true, true, 160)]
    public void RoundTrip_Preserves_AllFields(bool showSignatures, bool hideToolMessages, bool ignoreReducedMotion, int stickerSize)
    {
        var original = new UiPrefs.Prefs
        {
            ShowSignatures = showSignatures,
            HideToolMessages = hideToolMessages,
            IgnoreReducedMotion = ignoreReducedMotion,
            AttentionStickerSize = stickerSize,
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(original.ShowSignatures, parsed.ShowSignatures);
        Assert.Equal(original.HideToolMessages, parsed.HideToolMessages);
        Assert.Equal(original.IgnoreReducedMotion, parsed.IgnoreReducedMotion);
        Assert.Equal(original.AttentionStickerSize, parsed.AttentionStickerSize);
    }

    // — Контракт с workspace.js / attention.js —

    [Fact]
    public void Serialize_FieldNames_MatchJsReader()
    {
        // workspace.js читает p.IgnoreReducedMotion, attention.js —
        // p.AttentionStickerSize из этого же ключа (UI_PREFS_KEY). Имена
        // полей — PascalCase как свойства C#; если когда-нибудь появится
        // camelCase-политика, JS-ридеры надо править.
        var json = UiPrefs.Serialize(new UiPrefs.Prefs { IgnoreReducedMotion = true });
        Assert.Contains("\"IgnoreReducedMotion\":true", json);
        Assert.Contains("\"ShowSignatures\":true", json);
        Assert.Contains("\"AttentionStickerSize\":48", json);
    }

    // — NOTIFICATIONS (волна 1): NotificationsMax / NotificationsPosition —

    [Fact]
    public void Parse_NotificationDefaults()
    {
        var prefs = UiPrefs.Parse(null);
        Assert.Equal(10, prefs.NotificationsMax);
        Assert.Equal("top", prefs.NotificationsPosition);
    }

    [Fact]
    public void Parse_BrokenJson_NotificationDefaults()
    {
        var prefs = UiPrefs.Parse("{not json");
        Assert.Equal(10, prefs.NotificationsMax);
        Assert.Equal("top", prefs.NotificationsPosition);
    }

    [Fact]
    public void RoundTrip_NotificationFields()
    {
        var original = new UiPrefs.Prefs
        {
            NotificationsMax = 25,
            NotificationsPosition = "bottom",
        };

        var parsed = UiPrefs.Parse(UiPrefs.Serialize(original));

        Assert.Equal(25, parsed.NotificationsMax);
        Assert.Equal("bottom", parsed.NotificationsPosition);
    }

    [Fact]
    public void Serialize_NotificationFieldNames()
    {
        // NotificationPanel.razor читает эти поля из того же ключа (UiPrefs.StorageKey).
        var json = UiPrefs.Serialize(new UiPrefs.Prefs { NotificationsPosition = "bottom" });
        Assert.Contains("\"NotificationsMax\":10", json);
        Assert.Contains("\"NotificationsPosition\":\"bottom\"", json);
    }
}
