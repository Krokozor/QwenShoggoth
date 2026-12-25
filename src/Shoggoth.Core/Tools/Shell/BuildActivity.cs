using System.Text.Json.Serialization;

namespace Shoggoth.Core.Tools.Shell;

/// <summary>Обращения к shell с is_build=true. Метка не подтверждает, что проект собран.</summary>
public sealed record BuildActivity(int Requests, int ZeroExit, int AllowedNonZero, int OtherExit, int Timeouts)
{
    // Включая отмену во время ожидания очереди и отказ запуска процесса.
    [JsonIgnore]
    public int NoResult => Requests - ZeroExit - AllowedNonZero - OtherExit - Timeouts;
}

/// <summary>Один писатель — последовательный цикл вызовов инструментов одного хода.</summary>
internal sealed class BuildActivityCounter
{
    private int _requests;
    private int _zeroExit;
    private int _allowedNonZero;
    private int _otherExit;
    private int _timeouts;

    public void Requested() => _requests++;

    public void Returned(ShellRunResult result, int successExitCode)
    {
        if (result.TimedOut) _timeouts++;
        else if (result.ExitCode == -1) return; // IShellService не получил код.
        else if (result.ExitCode == 0) _zeroExit++;
        else if (result.ExitCode == successExitCode) _allowedNonZero++;
        else _otherExit++;
    }

    public BuildActivity Snapshot() => new(_requests, _zeroExit, _allowedNonZero, _otherExit, _timeouts);
}
