using Shoggoth.Core.Agents;
using Shoggoth.Core.Tools.Shell;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Воспроизведение production-цепочки (TOOL_VISIBILITY волна 4, смоук):
/// processes.json на диске → ResolveRecordsPath через FileAgentStore →
/// LoadAgent → ListRecords. Если здесь записи видны — проблема не в менеджере.
/// </summary>
public class DetachedLoadReproTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_repro_" + Guid.NewGuid().ToString("N")[..8]);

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
    public void HandwrittenProcessesJson_LoadAgent_ListRecords()
    {
        Directory.CreateDirectory(_root);
        var store = new FileAgentStore(new JsonFileStore(_root));
        var manager = new DetachedProcessManager();
        manager.ResolveRecordsPath = agentId =>
            store.ResolveAgentPath(agentId.Value, Path.Combine("detach", "processes.json"));

        // Файл, записанный «от руки» (как в смоуке): PascalCase, offset-дата.
        var agentDir = store.ResolveAgentPath("c473119d", "");
        Directory.CreateDirectory(Path.Combine(agentDir, "detach"));
        File.WriteAllText(
            Path.Combine(agentDir, "detach", "processes.json"),
            """
            [
              {
                "Pid": 36672,
                "Command": "powershell -Command Start-Sleep 600 (smoke)",
                "LogPath": "V:\\smoke_test.log",
                "StartedAt": "2026-12-10T22:50:15.3927215+03:00",
                "Alive": true,
                "ExitCode": null,
                "ExitedAt": null
              },
              {
                "Pid": 999999,
                "Command": "echo smoke-finished",
                "LogPath": "V:\\smoke_test.log",
                "StartedAt": "2026-12-10T22:45:15.4072278+03:00",
                "Alive": false,
                "ExitCode": 0,
                "ExitedAt": "2026-12-10T22:46:15.4082275+03:00"
              }
            ]
            """);

        var id = new AgentId("c473119d");
        manager.LoadAgent(id);
        var records = manager.ListRecords(id);

        Assert.Equal(2, records.Count);
        Assert.Contains(records, r => r.Pid == 999999 && !r.Alive && r.ExitCode == 0);
    }
}