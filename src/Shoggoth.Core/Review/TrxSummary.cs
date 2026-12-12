using System.Xml;

namespace Shoggoth.Core.Review;

/// <summary>Нет полного набора валидных отчётов — нельзя подтверждать прохождение тестов.</summary>
internal sealed record TrxSummary(int Executed, bool Failed)
{
    public static TrxSummary? Read(string directory)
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
                using var stream = File.OpenRead(file);
                using var xml = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    MaxCharactersInDocument = 32 * 1024 * 1024,
                });
                var counters = false;
                var inSummary = false;
                while (xml.Read())
                {
                    if (xml.NodeType != XmlNodeType.Element) continue;
                    if (xml.Depth == 0 && xml.LocalName != "TestRun") return null;
                    if (xml.Depth == 1)
                    {
                        inSummary = xml.LocalName == "ResultSummary";
                        if (inSummary && xml.GetAttribute("outcome") is "Failed" or "Aborted" or "Error")
                            failed = true;
                    }
                    if (!inSummary || xml.Depth != 2 || xml.LocalName != "Counters") continue;
                    if (counters || !int.TryParse(xml.GetAttribute("executed"), out var executed)
                        || !int.TryParse(xml.GetAttribute("failed"), out var failures)
                        || !int.TryParse(xml.GetAttribute("passed"), out var passed)
                        || executed < 0 || failures < 0 || passed < 0 || executed > int.MaxValue - total)
                        return null;
                    counters = true;
                    total += executed;
                    failed |= failures > 0 || passed != executed;
                }
                if (!counters) return null;
            }
            return new(total, failed);
        }
        catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
