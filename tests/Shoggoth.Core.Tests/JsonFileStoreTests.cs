using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// JsonFileStore.Resolve (W5-8, волна 5): defense-in-depth — путь обязан
/// оставаться под корнем хранилища. Сейчас все вызовы внутренне-сгенерированные,
/// но Resolve — публичный seam хранилища.
/// </summary>
public class JsonFileStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_jsonstore_" + Guid.NewGuid().ToString("N")[..8]);

    public JsonFileStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    [Fact]
    public void Resolve_NormalPath_UnderRoot()
    {
        var store = new JsonFileStore(_root);

        var full = store.Resolve(Path.Combine("agents", "abc123", "state.json"));

        Assert.StartsWith(_root, full);
        Assert.EndsWith(Path.Combine("agents", "abc123", "state.json"), full);
    }

    [Fact]
    public void Resolve_Traversal_Throws()
    {
        var store = new JsonFileStore(_root);

        Assert.Throws<ArgumentException>(() => store.Resolve(Path.Combine("agents", "..", "..", "evil.json")));
        Assert.Throws<ArgumentException>(() => store.Resolve("..\\evil.json"));
    }

    [Fact]
    public void Resolve_AbsolutePathOutsideRoot_Throws()
    {
        var store = new JsonFileStore(_root);
        var outside = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N")[..8] + ".json");

        Assert.Throws<ArgumentException>(() => store.Resolve(outside));
    }

    [Fact]
    public void Resolve_RootItself_Allowed()
    {
        var store = new JsonFileStore(_root);

        // Resolve("") → корень хранилища — легитимный случай (обход каталога).
        var full = store.Resolve(string.Empty);

        Assert.Equal(Path.GetFullPath(_root), full.TrimEnd(Path.DirectorySeparatorChar));
    }
}