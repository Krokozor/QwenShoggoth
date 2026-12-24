using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Guard-тест контракта композера с scroll.js (CONSOLIDATION, Фаза 0):
/// автоподгон высоты и paste-вложения опираются на атрибуты textarea,
/// которые рендерят Razor, а читает JS. Переименование на одной стороне
/// молча ломает автоподгон/paste. Драфт больше не на атрибутах — его
/// персистит C#-сторона (AgentDraftStore), scroll.js к нему не прикасается.
/// </summary>
public class ScrollJsContractTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !dir.EnumerateFiles("*.slnx").Any()
               && !dir.EnumerateFiles("*.sln").Any())
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ReadHostFile(params string[] parts)
    {
        var path = Path.Combine(RepoRoot(), "src", "Shoggoth.Host", Path.Combine(parts));
        Assert.True(File.Exists(path), $"Файл не найден: {path}");
        return File.ReadAllText(path);
    }

    private static string ReadScrollJs() => ReadHostFile("wwwroot", "scroll.js");

    [Theory]
    // Атрибут, рендерившийся Razor, — форма чтения в scroll.js.
    [InlineData("data-autogrow", "data-autogrow")]
    [InlineData("data-paste-agent", "dataset.pasteAgent")]
    public void ComposerAttribute_IsRenderedAndRead(string attribute, string jsForm)
    {
        var composer = ReadHostFile("Components", "Chat", "ChatComposer.razor");
        var agentChat = ReadHostFile("Components", "Pages", "AgentChat.razor");
        Assert.True(
            composer.Contains(attribute, StringComparison.Ordinal)
                || agentChat.Contains(attribute, StringComparison.Ordinal),
            $"{attribute} не рендерится ни в ChatComposer, ни в AgentChat");
        Assert.Contains(jsForm, ReadScrollJs());
    }

    [Fact]
    public void AutoGrowAll_IsDefinedInScrollJs()
        => Assert.Contains("window.autoGrowAll", ReadScrollJs());
}
