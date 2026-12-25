using System.Diagnostics;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Убийство сирот с потерянным реестром (IShellService.KillProcessesReferencingAsync):
/// detach-обёртка держит редирект лога в командной строке — скан по пути лога должен
/// найти её и убить дерево (потомок унаследовал хендл на файл). Windows-only (CIM) —
/// на других ОС скип, как у ShellToolTests.
/// </summary>
public class DetachedOrphanKillTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_orphankill_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly List<Process> _started = [];

    public DetachedOrphanKillTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var process in _started)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // best-effort уборка
            }

            process.Dispose();
        }

        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    /// <summary>Форма ShellService.StartDetachedAsync: редирект в командной строке.</summary>
    private Process StartDetached(string logPath)
    {
        var psi = new ProcessStartInfo(
            "cmd.exe", $"/c ping -n 60 127.0.0.1 > \"{logPath}\" 2>&1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var process = Process.Start(psi)!;
        _started.Add(process);
        return process;
    }

    [Fact]
    public async Task KillProcessesReferencing_KillsWrapperTree_HoldingLog()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var logPath = Path.Combine(_root, "detach", "detach_20261220-135702_46de9932.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var wrapper = StartDetached(logPath);

        var killed = await new ShellService().KillProcessesReferencingAsync([logPath]);

        Assert.Equal(1, killed);
        Assert.True(wrapper.WaitForExit(15_000), "дерево обёртки не убилось");
    }

    [Fact]
    public async Task KillProcessesReferencing_NoMatch_ReturnsZero()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var logPath = Path.Combine(
            _root, "detach", "detach_nobody_" + Guid.NewGuid().ToString("N")[..8] + ".log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

        var killed = await new ShellService().KillProcessesReferencingAsync([logPath]);

        Assert.Equal(0, killed);
    }
}