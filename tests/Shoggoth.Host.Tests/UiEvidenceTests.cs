using System.IO.Compression;
using Shoggoth.Host.Components;

namespace Shoggoth.Host.Tests;

public class UiEvidenceTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public void Evidence_BindsToCriterionRevisionAndTaskAndExpires()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new UiEvidence(dir.FullName);
            var sha = new string('a', 40);
            var run = new UiRun(sha, "Raise priority", "Row visible", "Visible", true);
            var package = UiEvidence.Pack(run, Png, Png, null);
            store.Attach("T-1", "Rule", package);
            Assert.Null(store.Load("T-2", "Rule"));
            Assert.Null(store.Load("T-1", "New rule"));
            var loaded = store.Load("T-1", "Rule")!;
            Assert.True(loaded.Run.Matches(sha));
            Assert.False(loaded.Run.Matches(new string('b', 40)));
            Assert.Equal(Png, loaded.Before);
            Assert.Throws<InvalidDataException>(() => store.Attach("T-1", "Rule", [1, 2]));
            Assert.Throws<InvalidDataException>(() => store.Attach("T-1", "Rule",
                UiEvidence.Pack(run with { Passed = false }, Png, Png, null)));
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true)) zip.CreateEntry("trace.trace");
            store.Attach("T-1", "Rule", UiEvidence.Pack(run with { Passed = false }, Png, Png, stream.ToArray()));
            Assert.NotNull(store.Load("T-1", "Rule")!.Trace);
            var file = Assert.Single(dir.GetFiles("*.zip", SearchOption.AllDirectories));
            file.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-8);
            Assert.Null(store.Load("T-1", "Rule"));
            Assert.False(File.Exists(file.FullName));
        }
        finally { dir.Delete(true); }
    }
}
