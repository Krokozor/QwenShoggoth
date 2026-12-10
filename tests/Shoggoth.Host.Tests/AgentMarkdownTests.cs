using Shoggoth.Host;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Регрессии D-1 (аудит волны 4): stored XSS в чате агента.
/// Сырой HTML должен экранироваться, ссылки с опасными схемами — гаситься.
/// </summary>
public class AgentMarkdownTests
{
    [Theory]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<a href=\"#\" onclick=\"evil()\">click</a>")]
    [InlineData("<iframe src=\"javascript:alert(1)\"></iframe>")]
    public void RawHtml_IsEscaped(string input)
    {
        var html = AgentMarkdown.Render(input);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;", html);
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](JaVaScRiPt:alert(1))")]
    [InlineData("[x](  javascript:alert(1)  )")]
    [InlineData("[x](vbscript:msgbox(1))")]
    [InlineData("[x](data:text/html;base64,PHNjcmlwdD4=)")]
    public void DangerousLinkSchemes_Neutralized(string input)
    {
        var html = AgentMarkdown.Render(input);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vbscript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"#\"", html);
    }

    [Theory]
    [InlineData("[x](https://example.com/page)")]
    [InlineData("[x](http://example.com)")]
    [InlineData("[m](mailto:a@b.c)")]
    [InlineData("[r](/relative/path)")]
    [InlineData("[f](#fragment)")]
    [InlineData("[q](https://example.com/?a=1&b=2)")]
    public void SafeLinks_PassThrough(string input)
    {
        var html = AgentMarkdown.Render(input);
        Assert.Contains("<a href=", html);
        Assert.DoesNotContain("href=\"#\"", html);
    }

    [Fact]
    public void Image_DataImageAllowed_OtherDataBlocked()
    {
        var ok = AgentMarkdown.Render("![i](data:image/png;base64,AAA)");
        Assert.Contains("data:image/png", ok);

        var bad = AgentMarkdown.Render("![i](data:text/html,<script>alert(1)</script>)");
        Assert.DoesNotContain("data:text/html", bad, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", bad, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Image_HttpSrc_PassesThrough()
    {
        var html = AgentMarkdown.Render("![i](https://example.com/a.png)");
        Assert.Contains("src=\"https://example.com/a.png\"", html);
    }

    [Fact]
    public void TextMentioningHrefAttribute_NotRewritten()
    {
        // Текстовое содержимое экранируется DisableHtml (кавычки → &quot;),
        // санитайзер атрибутов его не трогает — и оно безопасно для браузера.
        var html = AgentMarkdown.Render("text with href=\"javascript:alert(1)\" inside");
        Assert.DoesNotContain("<a href", html);
        Assert.Contains("href=", html);
    }

    [Fact]
    public void Empty_AndNull_RenderToEmptyString()
    {
        Assert.Equal("", AgentMarkdown.Render(null));
        Assert.Equal("", AgentMarkdown.Render("   "));
    }

    [Fact]
    public void NormalMarkdown_StillRenders()
    {
        var html = AgentMarkdown.Render("**bold**\nline2");
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("<br />", html); // UseSoftlineBreakAsHardlineBreak
    }
}
