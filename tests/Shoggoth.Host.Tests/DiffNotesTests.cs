using Shoggoth.Host.Components;

namespace Shoggoth.Host.Tests;

public class DiffNotesTests
{
    [Fact]
    public void RangesFollowTheSideAndKeepTheirOriginalQuotation()
    {
        var comparison = new ReviewDiff("Исполнитель", "task...agent");
        var diff = DiffSnapshot.Parse(comparison, "aaaa", "bbbb", """
            diff --git a/file name.cs b/file name.cs
            --- a/file name.cs
            +++ b/file name.cs
            @@ -12,2 +12,3 @@
             context
            -before
            +after
            +second
            diff --git a/two.cs b/two.cs
            --- a/two.cs
            +++ b/two.cs
            @@ -1 +1 @@
            -removed
            +new
            """);
        var line = diff.Files[0].Lines.Single(l => l.Text == "+after");
        var a = diff.Note(diff.Files[0], line, 2, "Почему?");
        var b = diff.Note(diff.Files[1], diff.Files[1].Lines.Single(l => l.Text == "-removed"), 1, "Вернуть");
        Assert.Equal("file name.cs", a.Path);
        Assert.Equal(13, a.Start);
        Assert.Equal("bbbb", a.Revision);
        Assert.Equal("aaaa", b.Revision);
        Assert.Contains("2–3", a.Locate("cccc", "header\nafter\nsecond\n"));
        Assert.Contains("устарело", b.Locate("dddd", "replacement"));
        Assert.Contains("неоднозначно", a.Locate("cccc", "after\nsecond\nafter\nsecond"));
        Assert.Contains("removed", b.Describe());
        Assert.Contains("13–14", a.Describe());
        Assert.Throws<InvalidOperationException>(() => diff.Note(diff.Files[0], line, 3, "too far"));
    }
}
