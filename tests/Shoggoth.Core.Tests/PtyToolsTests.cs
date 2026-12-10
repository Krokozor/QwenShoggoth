using System.Text;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Чистые функции PTY-тулз (волна 5, W5-13): сборка байтов ввода и
/// спецклавиши. Без реального ConPTY — логика BuildInputBytes/TryGetKeyBytes
/// полностью детерминирована.
/// </summary>
public class PtyToolsTests
{
    [Fact]
    public void BuildInputBytes_TextOnly_EnterByDefault_AppendsCr()
    {
        var (bytes, error) = PtySendTool.BuildInputBytes("привет", string.Empty, enter: true);

        Assert.Null(error);
        Assert.EndsWith("\r", Encoding.UTF8.GetString(bytes));
        Assert.StartsWith("привет", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void BuildInputBytes_Newlines_NormalizedToCr()
    {
        var (bytes, error) = PtySendTool.BuildInputBytes("a\nb\r\nc", string.Empty, enter: false);

        Assert.Null(error);
        Assert.Equal("a\rb\r\nc".Replace("\r\n", "\r"), Encoding.UTF8.GetString(bytes));
        // Каждая \n и \r\n → один \r
        Assert.DoesNotContain("\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void BuildInputBytes_EnterFalse_NoTrailingCr()
    {
        var (bytes, error) = PtySendTool.BuildInputBytes("x", string.Empty, enter: false);

        Assert.Null(error);
        Assert.Equal("x", Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("tab", new byte[] { 0x09 })]
    [InlineData("escape", new byte[] { 0x1B })]
    [InlineData("ctrl_c", new byte[] { 0x03 })]
    [InlineData("ctrl_d", new byte[] { 0x04 })]
    [InlineData("up", new byte[] { 0x1B, (byte)'[', (byte)'A' })]
    [InlineData("down", new byte[] { 0x1B, (byte)'[', (byte)'B' })]
    [InlineData("f1", new byte[] { 0x1B, (byte)'O', (byte)'P' })]
    [InlineData("f5", new byte[] { 0x1B, (byte)'[', (byte)'1', (byte)'5', (byte)'~' })]
    public void TryGetKeyBytes_KnownKeys(string key, byte[] expected)
    {
        Assert.True(PtySendTool.TryGetKeyBytes(key, out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void TryGetKeyBytes_UnknownKey_False()
    {
        Assert.False(PtySendTool.TryGetKeyBytes("ctrl_alt_del", out _));
    }

    [Fact]
    public void BuildInputBytes_UnknownKey_Error()
    {
        var (bytes, error) = PtySendTool.BuildInputBytes(string.Empty, "nope", enter: false);

        Assert.Empty(bytes);
        Assert.NotNull(error);
        Assert.Contains("неизвестная клавиша", error);
    }

    [Fact]
    public void BuildInputBytes_NothingToSend_Error()
    {
        var (bytes, error) = PtySendTool.BuildInputBytes(string.Empty, string.Empty, enter: false);

        Assert.Empty(bytes);
        Assert.NotNull(error);
        Assert.Contains("нечего отправлять", error);
    }

    [Fact]
    public void BuildInputBytes_TextWithEnterFalse_NoCr()
    {
        var (bytes, error) = PtySendTool.BuildInputBytes("y", string.Empty, enter: false);

        Assert.Null(error);
        Assert.Equal("y", Encoding.UTF8.GetString(bytes));
    }

    // ── DetectEncoding (W5-9): BOM-детект EditFileTool ─────────────────────

    [Fact]
    public void DetectEncoding_Utf8Bom_Detected()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a' };
        var (encoding, header) = Shoggoth.Core.Tools.Files.EditFileTool.DetectEncoding(bytes);

        Assert.Equal(3, header);
        Assert.True(encoding.GetPreamble().Length > 0); // UTF-8 с BOM
        Assert.Equal("a", encoding.GetString(bytes, header, bytes.Length - header));
    }

    [Fact]
    public void DetectEncoding_Utf16Le_Detected()
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("я")).ToArray();
        var (encoding, header) = Shoggoth.Core.Tools.Files.EditFileTool.DetectEncoding(bytes);

        Assert.Equal(2, header);
        Assert.Equal("я", encoding.GetString(bytes, header, bytes.Length - header));
    }

    [Fact]
    public void DetectEncoding_NoBom_Utf8Default()
    {
        var bytes = Encoding.UTF8.GetBytes("привет");
        var (encoding, header) = Shoggoth.Core.Tools.Files.EditFileTool.DetectEncoding(bytes);

        Assert.Equal(0, header);
        Assert.Equal("привет", encoding.GetString(bytes, header, bytes.Length - header));
        Assert.Empty(encoding.GetPreamble()); // UTF-8 без BOM
    }
}