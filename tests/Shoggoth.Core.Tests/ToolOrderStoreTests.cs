using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Хранилище runtime-порядка тулз (config/tools-order.json, ROLE_TOOL_ACCESS §4):
/// round-trip sparse-карты, отсутствующий/битый файл → пустая карта с предупреждением
/// (политика «битый конфиг не роняет хост», как у ToolLimitsStore).
/// </summary>
public class ToolOrderStoreTests : IDisposable
{
    private readonly TempRoot _temp = new("shoggoth_toolorder");
    private string _dir => _temp.Root;

    public void Dispose() => _temp.Dispose();

    private string FilePath => Path.Combine(_dir, "tools-order.json");

    [Fact]
    public void Load_MissingFile_Empty()
    {
        var orders = ToolOrderStore.Load(FilePath);

        Assert.Empty(orders);
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        ToolOrderStore.Save(FilePath, new Dictionary<string, int>
        {
            ["read_file"] = 100,
            ["shell"] = 500,
        });

        var loaded = ToolOrderStore.Load(FilePath);

        Assert.Equal(2, loaded.Count);
        Assert.Equal(100, loaded["read_file"]);
        Assert.Equal(500, loaded["shell"]);
    }

    [Fact]
    public void Load_CorruptFile_EmptyWithWarning()
    {
        File.WriteAllText(FilePath, "{ not json");

        string? warning = null;
        var orders = ToolOrderStore.Load(FilePath, message => warning = message);

        Assert.Empty(orders);
        Assert.NotNull(warning);
        Assert.Contains("tools-order.json", warning);
    }

    [Fact]
    public void Save_EmptyMap_WritesValidJson()
    {
        ToolOrderStore.Save(FilePath, new Dictionary<string, int>());

        var loaded = ToolOrderStore.Load(FilePath);

        Assert.Empty(loaded);
    }

    [Fact]
    public void Load_CaseInsensitive_ToolNames()
    {
        // Имена тулз в проекте регистронезависимы (реестр/ToolPolicy/ToolOrphans
        // используют OrdinalIgnoreCase); Load возвращает карту с той же семантикой.
        File.WriteAllText(FilePath, "{\"read_file\": 100}");

        var orders = ToolOrderStore.Load(FilePath);

        Assert.Equal(100, orders["READ_FILE"]);
        Assert.Equal(100, orders["Read_File"]);
    }
}