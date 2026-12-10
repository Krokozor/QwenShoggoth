namespace Shoggoth.Core.SelfBuild;

public enum WatchdogAction
{
    /// <summary>Exit 42 + маркер: pointer переключён — запускать новую версию.</summary>
    RestartNewVersion,

    /// <summary>Краш или штатный выход без маркера: перезапускать ту же версию.</summary>
    RestartSameVersion,

    /// <summary>Слишком много крашей подряд — сдаться и позвать человека.</summary>
    GiveUp,
}

/// <summary>
/// Чистое решение ватчдога (тестируемо без процессов): что делать после выхода
/// харнесса. Счётчик подряд крашей ведёт вызывающий (сброс — после «здорового»
/// прогона дольше healthyRun).
/// </summary>
public static class WatchdogPolicy
{
    public static WatchdogAction Decide(
        int exitCode,
        bool restartMarker,
        int consecutiveCrashes,
        int maxConsecutiveCrashes)
    {
        if (exitCode == RestartRequest.ExitCode && restartMarker)
        {
            return WatchdogAction.RestartNewVersion;
        }

        if (consecutiveCrashes >= maxConsecutiveCrashes)
        {
            return WatchdogAction.GiveUp;
        }

        return WatchdogAction.RestartSameVersion;
    }
}