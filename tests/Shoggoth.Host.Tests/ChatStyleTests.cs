using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// CHAT_STYLE_EDGES (волна 2): хелперы подписей и валидации цвета профиля.
/// Санитизация — защита от CSS-инъекции через конфиг (профиль — пользовательский
/// JSON, попадает в style-атрибут).
/// </summary>
public class ChatStyleTests
{
    // — SanitizeColor —

    [Theory]
    [InlineData("#a1b2c3", "#a1b2c3")]
    [InlineData("#A1B2C3", "#a1b2c3")]
    [InlineData("  #A1B2C3  ", "#a1b2c3")]
    public void SanitizeColor_Valid_NormalizesToLower(string input, string expected)
    {
        Assert.Equal(expected, ChatStyle.SanitizeColor(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#abc")]
    [InlineData("#a1b2c3d")]
    [InlineData("a1b2c3")]
    [InlineData("red")]
    [InlineData("#a1b2c3; background: url(x)")]
    [InlineData("expression(alert(1))")]
    public void SanitizeColor_Invalid_Null(string? input)
    {
        Assert.Null(ChatStyle.SanitizeColor(input));
    }

    // — ParseAgentFrom —

    [Theory]
    [InlineData("agent:abcdef12", "abcdef12")]
    [InlineData("agent:x", "x")]
    public void ParseAgentFrom_AgentId_ReturnsId(string input, string expected)
    {
        Assert.Equal(expected, ChatStyle.ParseAgentFrom(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("human")]
    [InlineData("runtime")]
    [InlineData("agent:")]
    [InlineData("")]
    public void ParseAgentFrom_NotAgent_Null(string? input)
    {
        Assert.Null(ChatStyle.ParseAgentFrom(input));
    }

    // — UserSignature —

    [Theory]
    [InlineData(null, "user")]
    [InlineData("human", "user")]
    [InlineData("", "user")]
    [InlineData("runtime", "runtime")]
    public void UserSignature_HumanOrRuntime(string? from, string expected)
    {
        Assert.Equal(expected, ChatStyle.UserSignature(from));
    }

    [Fact]
    public void UserSignature_Agent_UsesResolvedName()
    {
        Assert.Equal("от Директор", ChatStyle.UserSignature("agent:abcdef12", "Директор"));
    }

    [Fact]
    public void UserSignature_AgentUnknown_FallsBackToId()
    {
        // Сессия отправителя мертва/не найдена — подпись не должна падать.
        Assert.Equal("от abcdef12", ChatStyle.UserSignature("agent:abcdef12"));
    }

    [Fact]
    public void ServerChoice_ShowsLastSelectionAndCurrentFirstServer()
    {
        Assert.Equal(("Последний выбор — B", "Сейчас первым в списке стоит A."),
            ChatStyle.ServerChoice(["A"], "B"));
        Assert.Equal(("Последний выбор — A", "Сейчас первым в списке стоит B."),
            ChatStyle.ServerChoice(["B", "A"], "A"));
    }

    [Fact]
    public void ServerChoice_HiddenForAutoMissingOrMatchingSelection()
    {
        Assert.Null(ChatStyle.ServerChoice(null, "B"));
        Assert.Null(ChatStyle.ServerChoice([], "B"));
        Assert.Null(ChatStyle.ServerChoice(["A"], null));
        Assert.Null(ChatStyle.ServerChoice(["A", "B"], "A"));
    }

    // — AssistantSignature —

    [Fact]
    public void AssistantSignature_Full_TypeModelSlot()
    {
        Assert.Equal(
            "director · Qwen3-30B@slot-2",
            ChatStyle.AssistantSignature("director", "Qwen3-30B", "slot-2"));
    }

    [Fact]
    public void AssistantSignature_EmptyModel_SlotOnly()
    {
        // D-10: одномодельный сервер — модель пустая, слот есть.
        Assert.Equal("worker · @slot-1", ChatStyle.AssistantSignature("worker", "", "slot-1"));
        Assert.Equal("worker · @slot-1", ChatStyle.AssistantSignature("worker", null, "slot-1"));
    }

    [Fact]
    public void AssistantSignature_NoServer_OldHistory()
    {
        // Старая история (ServerId не писали): только тип, без «@».
        Assert.Equal("worker", ChatStyle.AssistantSignature("worker", "qwen", null));
        Assert.Equal("агент", ChatStyle.AssistantSignature(null, null, null));
        Assert.Equal("агент", ChatStyle.AssistantSignature("", null, null));
    }
}