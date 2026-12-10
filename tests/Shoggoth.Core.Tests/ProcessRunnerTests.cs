using Shoggoth.Infrastructure.SelfBuild;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Регрессии D-7 (аудит волны 4): ProcessRunner не должен висеть навсегда,
/// если потомок унаследовал пайпы stdout/stderr; внешняя отмена не должна
/// рапортоваться как «Таймаут».
/// </summary>
public class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_NormalProcess_OutputAndExitCode()
    {
        var runner = new ProcessRunner();

        var result = await runner.RunAsync("cmd.exe", ["/c", "echo", "hello"]);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello", result.Output);
    }

    [Fact]
    public async Task RunAsync_Timeout_ReportsTimeout()
    {
        var runner = new ProcessRunner();

        var result = await runner.RunAsync(
            "cmd.exe", ["/c", "ping", "-n", "30", "127.0.0.1"], timeoutSeconds: 1);

        Assert.False(result.Success);
        Assert.Contains("Таймаут 1s", result.Error);
    }

    [Fact]
    public async Task RunAsync_ExternalCancellation_NotReportedAsTimeout()
    {
        // D-7: shutdown хоста / отмена пересборки — не «Таймаут Ns».
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource();
        var task = runner.RunAsync(
            "cmd.exe", ["/c", "ping", "-n", "30", "127.0.0.1"], cancellationToken: cts.Token);

        await Task.Delay(300);
        cts.Cancel();
        var result = await task;

        Assert.False(result.Success);
        Assert.Contains("отменён", result.Error);
        Assert.DoesNotContain("Таймаут", result.Error);
    }

    [Fact]
    public async Task RunAsync_ChildHoldingPipes_ReturnsWithoutHang()
    {
        // D-7: cmd запускает фонового потомка (start /b), который наследует
        // stdout-пайп и живёт дальше родителя. Раньше ReadToEndAsync висел
        // навсегда; теперь — grace-дедлайн + частичный вывод + диагноз.
        var runner = new ProcessRunner(pipeReadGrace: TimeSpan.FromMilliseconds(200));

        var result = await runner.RunAsync(
            "cmd.exe", ["/c", "start", "/b", "ping", "-n", "3", "127.0.0.1"]);

        // Родительский cmd завершился успешно — раннер вернулся, а не завис.
        Assert.True(result.Success);
        Assert.Contains("потомок держал пайпы", result.Error);
    }
}
