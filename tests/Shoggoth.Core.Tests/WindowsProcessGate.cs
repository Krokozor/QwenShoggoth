namespace Shoggoth.Core.Tests;

/// <summary>
/// Удерживает реальную команду Windows до проверки трекинга. Сигнал остаётся
/// выставленным, даже если PowerShell ещё только стартует. В лог попадает PID
/// самого PowerShell, который при start /b должен пережить cmd-обёртку.
/// </summary>
internal sealed class WindowsProcessGate : IDisposable
{
    private readonly EventWaitHandle _release;

    public WindowsProcessGate()
    {
        var name = $"shoggoth_exit_{Guid.NewGuid():N}";
        _release = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        Command = "powershell.exe -NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; " +
            $"$gate=[Threading.EventWaitHandle]::OpenExisting('{name}'); " +
            "if (-not $gate.WaitOne(30000)) { exit 1 }; [Console]::WriteLine($PID)\"";
    }

    public string Command { get; }

    public void Release() => _release.Set();

    public void Dispose()
    {
        Release(); // Не оставлять потомка висеть при ошибке проверки.
        _release.Dispose();
    }
}
