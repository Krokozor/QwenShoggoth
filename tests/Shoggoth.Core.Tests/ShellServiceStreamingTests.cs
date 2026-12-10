using System.Collections.Concurrent;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Стрим живого вывода shell (TOOL_VISIBILITY волна 3): onOutput
/// IShellService.RunAsync получает чанки stdout/stderr по мере чтения пайпов
/// (ProcessSupport.ReadCappedAsync → onChunk). Windows-only (cmd/powershell) —
/// на других ОС скип, как у ShellToolTests.
/// </summary>
public class ShellServiceStreamingTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_shellstream_" + Guid.NewGuid().ToString("N")[..8]);

    public ShellServiceStreamingTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task RunAsync_OnOutput_StreamsStdoutChunks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var chunks = new ConcurrentQueue<string>();
        var result = await new ShellService().RunAsync(
            _root, "echo hello", ShellInterpreter.Cmd, 30, default, chunks.Enqueue);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello", string.Concat(chunks));
    }

    [Fact]
    public async Task RunAsync_OnOutput_StreamsStderrChunks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var chunks = new ConcurrentQueue<string>();
        var result = await new ShellService().RunAsync(
            _root, "cmd /c echo oops 1>&2", ShellInterpreter.Cmd, 30, default, chunks.Enqueue);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("oops", string.Concat(chunks));
        Assert.Contains("oops", result.Error);
    }

    [Fact]
    public async Task RunAsync_WithoutOnOutput_WorksAsBefore()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Регрессия: onOutput не обязателен — старый путь не сломан.
        var result = await new ShellService().RunAsync(_root, "echo hi", ShellInterpreter.Cmd, 30);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hi", result.Output);
    }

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
}