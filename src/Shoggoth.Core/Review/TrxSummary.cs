using System.Globalization;
using System.Xml;

namespace Shoggoth.Core.Review;

/// <summary>Нет полного набора валидных отчётов — нельзя подтверждать прохождение тестов.</summary>
internal sealed record TrxSummary(int Executed, bool Failed)
{
    private static readonly string[] FailureCounters =
    [
        "error", "timeout", "aborted", "inconclusive", "passedButRunAborted",
        "notRunnable", "disconnected", "inProgress", "pending",
    ];

    public static TrxSummary? Read(string directory, Dictionary<string, string>? outcomes = null)
    {
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return null;
            var files = Directory.EnumerateFiles(directory, "*.trx").Take(101).ToArray();
            if (files.Length is 0 or > 100) return null;
            var total = 0;
            var failed = false;
            foreach (var file in files)
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return null;
                var report = ReadReport(file, outcomes);
                if (report is null || report.Executed > int.MaxValue - total) return null;
                total += report.Executed;
                failed |= report.Failed;
            }
            return new(total, failed);
        }
        catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static TrxSummary? ReadReport(string file, Dictionary<string, string>? outcomes)
    {
        using var stream = File.OpenRead(file);
        using var xml = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 32 * 1024 * 1024,
        });
        var summaryFailed = false;
        var inResults = false;
        int passedTests = 0, failedTests = 0;
        var seenSummary = false;
        var inSummary = false;
        var failed = false;
        TrxSummary? report = null;
        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element) continue;
            if (xml.Depth == 0 && xml.LocalName != "TestRun") return null;
            if (xml.Depth == 1)
            {
                inResults = xml.LocalName == "Results";
                inSummary = xml.LocalName == "ResultSummary";
                if (!inSummary) continue;
                if (seenSummary) return null;
                seenSummary = true;
                switch (xml.GetAttribute("outcome"))
                {
                    case "Completed" or "Passed":
                        break;
                    case "Failed" when outcomes != null:
                        summaryFailed = true;
                        break;
                    case "Failed" or "Aborted" or "Error" or "Timeout" or "NotRunnable" or "Disconnected":
                        failed = true;
                        break;
                    default:
                        return null;
                }
            }

            if (outcomes != null && inResults && xml.Depth == 2 && xml.LocalName == "UnitTestResult")
            {
                var name = xml.GetAttribute("testName");
                var outcome = xml.GetAttribute("outcome");
                if (string.IsNullOrWhiteSpace(name) || outcome == null || !outcomes.TryAdd(name, outcome))
                    return null;
                if (outcome == "Passed") passedTests++;
                else if (outcome == "Failed") failedTests++;
                else if (outcome != "NotExecuted") return null;
            }
            if (!inSummary || xml.Depth != 2 || xml.LocalName != "Counters") continue;
            if (report is not null) return null;
            int? Count(string name) =>
                int.TryParse(xml.GetAttribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? n : null;

            if (Count("executed") is not int executed || Count("failed") is not int failures
                || Count("passed") is not int passed || passed > executed || failures > executed - passed)
                return null;

            // total может включать пропущенные тесты. Они не подтверждают выполнение.
            if (xml.GetAttribute("total") is not null && (Count("total") is not int total || total < executed))
                return null;
            foreach (var name in FailureCounters)
            {
                if (xml.GetAttribute(name) is null) continue;
                if (Count(name) is not int count) return null;
                failed |= count > 0;
            }
            if (outcomes != null && (passedTests != passed || failedTests != failures ||
                failed || summaryFailed != (failures > 0) || passed + failures != executed)) return null;
            report = new(executed, failed || failures > 0 || passed != executed);
            // Дочитываем XML, чтобы обрыв после Counters не засчитался как успех.
        }
        return report;
    }
}
