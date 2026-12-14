using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Images;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// load_image (TOOL_EXPANSION волна E): валидация путей (песочница ToolPaths,
/// whitelist картинок, размер), стейджинг через ToolContext.StageImage,
/// fallback «голое значение → массив» (биндер волны R).
/// </summary>
public class LoadImageToolTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_loadimage_" + Guid.NewGuid().ToString("N")[..8]);

    public LoadImageToolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private LoadImageTool NewTool(
        long maxUploadBytes = 10 * 1024 * 1024, ToolLimitsOptions? limits = null) =>
        new(new MultimodalOptions { MaxUploadBytes = maxUploadBytes }, limits);

    private static ToolContext NewContext(string? workDir, bool withStaging = true)
    {
        var context = new ToolContext { AgentId = AgentId.New(), WorkDir = workDir };
        if (withStaging)
        {
            // Фейковый стейджинг: тулз зовёт его и отчитывается; добавление в
            // StagedImages — забота провайдера/цикла (тестируется в AgentLoopTests).
            context.StageImage = path =>
                new ChatAttachment { Path = path, Mime = "image/png", SizeBytes = 10 };
        }

        return context;
    }

    private string WriteFile(string relativePath, long bytes = 10)
    {
        var full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
        return full;
    }

    [Fact]
    public async Task ValidPng_AbsolutePath_Staged()
    {
        var file = WriteFile("shot.png");
        var tool = NewTool();

        var result = await tool.ExecuteAsync($$"""{"paths":["{{file.Replace("\\", "/")}}"]}""", NewContext(_root));

        Assert.Contains("Загружено изображений: 1", result);
        Assert.Contains("shot.png", result);
    }

    [Fact]
    public async Task ValidPng_RelativePath_ResolvesFromWorkDir()
    {
        WriteFile(Path.Combine("sub", "shot.png"));
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":["sub/shot.png"]}""", NewContext(_root));

        Assert.Contains("Загружено изображений: 1", result);
    }

    [Fact]
    public async Task SingleBareStringPath_Fallback()
    {
        // Биндер волны R: голое значение → коллекция из одного элемента.
        WriteFile("shot.png");
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":"shot.png"}""", NewContext(_root));

        Assert.Contains("Загружено изображений: 1", result);
    }

    [Fact]
    public async Task NonImage_Rejected()
    {
        WriteFile("notes.txt");
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":["notes.txt"]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
        Assert.Contains("не картинка", result);
    }

    [Fact]
    public async Task MissingFile_Error()
    {
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":["nope.png"]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
        Assert.Contains("не найден", result);
    }

    [Fact]
    public async Task OutsideWorkDir_Rejected()
    {
        // Песочница ToolPaths: относительный путь не выходит за WorkDir.
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":["../evil.png"]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public async Task TooLarge_Rejected()
    {
        WriteFile("big.png", bytes: 2048);
        var tool = NewTool(maxUploadBytes: 1024);

        var result = await tool.ExecuteAsync("""{"paths":["big.png"]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
        Assert.Contains("превышает лимит", result);
    }

    [Fact]
    public async Task NoStageImage_Error()
    {
        WriteFile("shot.png");
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":["shot.png"]}""", NewContext(_root, withStaging: false));

        Assert.StartsWith("Error:", result);
        Assert.Contains("стейджинг изображений недоступен", result);
    }

    [Fact]
    public async Task TooManyPaths_Error()
    {
        var paths = string.Join(",", Enumerable.Range(1, 9).Select(i => "\"shot.png\""));
        var tool = NewTool();

        var result = await tool.ExecuteAsync($$"""{"paths":[{{paths}}]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
        Assert.Contains("слишком много изображений", result);
    }

    [Fact]
    public async Task TooManyPaths_CustomLimitFromSettings()
    {
        // Кап за вызов — из настроек (config/tools.json → LoadImage):
        // лимит 2, три пути — ошибка.
        WriteFile("shot.png");
        var limits = new ToolLimitsOptions { LoadImage = { MaxImagesPerCall = 2 } };
        var tool = NewTool(limits: limits);
        var paths = string.Join(",", Enumerable.Range(1, 3).Select(i => "\"shot.png\""));

        var result = await tool.ExecuteAsync($$"""{"paths":[{{paths}}]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
        Assert.Contains("3 > 2", result);
    }

    [Fact]
    public async Task TooManyPaths_MinusOne_Unlimited()
    {
        // -1 = «без лимита»: кап контекста отключён, 9 картинок заходят.
        WriteFile("shot.png");
        var limits = new ToolLimitsOptions { LoadImage = { MaxImagesPerCall = -1 } };
        var tool = NewTool(limits: limits);
        var paths = string.Join(",", Enumerable.Range(1, 9).Select(i => "\"shot.png\""));

        var result = await tool.ExecuteAsync($$"""{"paths":[{{paths}}]}""", NewContext(_root));

        Assert.Contains("Загружено изображений: 9", result);
    }

    [Fact]
    public async Task PartialSuccess_ValidStagedInvalidReported()
    {
        WriteFile("ok.png");
        WriteFile("broken.txt");
        var tool = NewTool();

        var result = await tool.ExecuteAsync(
            """{"paths":["ok.png","broken.txt"]}""", NewContext(_root));

        Assert.Contains("Загружено изображений: 1", result);
        Assert.Contains("broken.txt", result);
        Assert.Contains("не картинка", result);
    }

    [Fact]
    public async Task EmptyPaths_Error()
    {
        var tool = NewTool();

        var result = await tool.ExecuteAsync("""{"paths":[]}""", NewContext(_root));

        Assert.StartsWith("Error:", result);
    }

    [Fact]
    public void Definition_SchemaIsValid()
    {
        var tool = NewTool();

        using var document = System.Text.Json.JsonDocument.Parse(tool.Definition.ParametersJsonSchema);
        Assert.Equal("object", document.RootElement.GetProperty("type").GetString());
        Assert.Equal("load_image", tool.Definition.Name);
        Assert.True(document.RootElement.GetProperty("properties").TryGetProperty("paths", out _));
    }
}