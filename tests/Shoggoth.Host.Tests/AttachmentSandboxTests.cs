using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Песочница путей вложений (аудит 2026-12-23 раунд 2 #5): drive-root
/// («V:\») после GetFullPath сохраняет трейлинг-сепаратор — префикс должен
/// строиться без двойного сепаратора, иначе все относительные пути отклонялись.
/// Тот же паттерн, что в AgentWorkspaceTests.IsInsideRoot_DriveRoot_NoDoubleSeparator.
/// </summary>
public class AttachmentSandboxTests
{
    [Theory]
    [InlineData(@"V:\foo.txt", @"V:\", true)]        // drive-root — исходный баг
    [InlineData(@"V:\work\a.txt", @"V:\work\", true)]
    [InlineData(@"V:\work\a.txt", @"V:\work", true)] // корень без трейлинг-сепаратора
    [InlineData(@"V:\other\a.txt", @"V:\work\", false)]
    [InlineData(@"C:\foo.txt", @"V:\", false)]       // другой диск — вне песочницы
    public void IsInsideRoot_DriveRoot_NoDoubleSeparator(string full, string root, bool expected)
    {
        Assert.Equal(expected, AttachmentSandbox.IsInsideRoot(full, root));
    }

    [Fact]
    public void IsInsideRoot_Traversal_Outside()
    {
        // Traversal отсекается вызывающим (GetFullPath уже применён), но проверка
        // не должна пропускать путь, вышедший за корень.
        Assert.False(AttachmentSandbox.IsInsideRoot(@"V:\secret.txt", @"V:\work"));
    }
}