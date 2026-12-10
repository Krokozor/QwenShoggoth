using Shoggoth.Core.Chat;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// MULTIMODAL (волна 2): Sanitize нелегитимных значений (правки руками) →
/// дефолты класса. Та же политика, что у ToolLimitsOptions.
/// </summary>
public class MultimodalOptionsTests
{
    [Fact]
    public void Sanitize_NonPositiveValues_ReplacedWithDefaults()
    {
        var options = new MultimodalOptions
        {
            MaxUploadBytes = 0,
            ImageTokenEstimate = -5,
            AllowedMimeTypes = [],
        };

        options.Sanitize();

        Assert.Equal(10 * 1024 * 1024, options.MaxUploadBytes);
        Assert.Equal(1024, options.ImageTokenEstimate);
        Assert.Contains("image/png", options.AllowedMimeTypes);
    }

    [Fact]
    public void Sanitize_LegitValues_Kept()
    {
        var options = new MultimodalOptions
        {
            MaxUploadBytes = 1234,
            ImageTokenEstimate = 99,
            AllowedMimeTypes = ["image/png"],
        };

        options.Sanitize();

        Assert.Equal(1234, options.MaxUploadBytes);
        Assert.Equal(99, options.ImageTokenEstimate);
        Assert.Equal(["image/png"], options.AllowedMimeTypes);
    }
}