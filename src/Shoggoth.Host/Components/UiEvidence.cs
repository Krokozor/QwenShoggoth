using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.Projects;

namespace Shoggoth.Host.Components;

public sealed record UiRun(string Revision, string Action, string Expected, string Actual, bool Passed)
{
    public bool Matches(string? sha) => string.Equals(Revision, sha, StringComparison.OrdinalIgnoreCase);
}

public sealed record UiCapture(UiRun Run, byte[] Before, byte[] After, byte[]? Trace);

/// <summary>Local reviewer imports. Never extract user-provided entry paths or forward screenshots to agents.</summary>
public sealed class UiEvidence(string projectDirectory)
{
    public const int Limit = 16 * 1024 * 1024;
    private readonly string _root = Path.Combine(projectDirectory, "ui-evidence");

    private string Location(string task, string criterion)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(task + "\0" + criterion));
        return Path.Combine(_root, Convert.ToHexString(key) + ".zip");
    }

    public static byte[] Pack(UiRun run, byte[] before, byte[] after, byte[]? trace)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] bytes)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(bytes);
            }
            Add("manifest.json", JsonSerializer.SerializeToUtf8Bytes(run));
            Add("before.png", before);
            Add("after.png", after);
            if (trace != null) Add("trace.zip", trace);
        }
        return buffer.ToArray();
    }

    public void Attach(string task, string criterion, byte[] bytes)
    {
        _ = Parse(bytes);
        Directory.CreateDirectory(_root);
        if (File.GetAttributes(_root).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var temp = Path.Combine(_root, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, Location(task, criterion), overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public UiCapture? Load(string task, string criterion)
    {
        var file = new FileInfo(Location(task, criterion));
        if (!file.Exists || file.Directory!.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > Limit) return null;
        if (Expired(file)) { file.Delete(); return null; }
        return Parse(File.ReadAllBytes(file.FullName));
    }

    public void Prune()
    {
        var root = new DirectoryInfo(_root);
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var file in root.EnumerateFiles("*.zip"))
            if (file.Name.Length == 68 && file.Name[..64].All(Uri.IsHexDigit) && Expired(file)) file.Delete();
    }

    private static bool Expired(FileInfo file) => file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7);

    private static UiCapture Parse(byte[] bytes)
    {
        if (bytes.Length > Limit) throw new InvalidDataException();
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var remaining = Limit;
        byte[] Read(string name, int maximum)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException(name);
            if (entry.Length <= 0 || entry.Length > maximum || entry.Length > remaining) throw new InvalidDataException(name);
            remaining -= (int)entry.Length;
            using var stream = entry.Open();
            var content = new byte[(int)entry.Length];
            stream.ReadExactly(content);
            return content;
        }

        byte[] Screenshot(string name)
        {
            var png = Read(name, 3 * 1024 * 1024);
            if (!png.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidDataException(name);
            return png;
        }

        var run = JsonSerializer.Deserialize<UiRun>(Read("manifest.json", 16384));
        if (run?.Revision?.Length is not (40 or 64) || !run.Revision.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(run.Action) || string.IsNullOrWhiteSpace(run.Expected) ||
            string.IsNullOrWhiteSpace(run.Actual) || zip.Entries.Count != (run.Passed ? 3 : 4))
            throw new InvalidDataException("manifest.json");
        var before = Screenshot("before.png");
        var after = Screenshot("after.png");
        var trace = run.Passed ? null : Read("trace.zip", Limit);
        if (trace != null && !trace.AsSpan().StartsWith("PK"u8)) throw new InvalidDataException("trace.zip");
        return new UiCapture(run, before, after, trace);
    }
}

public sealed class UiEvidenceCleanup(ProjectRegistry projects, ILogger<UiEvidenceCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            foreach (var project in projects.Containers)
            {
                try { new UiEvidence(project.ProjectDir).Prune(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not expire UI captures for {Project}", project.Project.Id);
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
