using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shoggoth.Core.Git;
using Shoggoth.Core.Security;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>One writer per agent session. Unlike LoopGuard, this never changes the tool call sequence.</summary>
public sealed class RepeatedFailureObserver(HostRuntimeOptions? options = null)
{
    private sealed record Attempt(string Fingerprint, string Sample);
    private readonly List<Attempt> _last = [];
    private string? _scope;
    private volatile string? _warning;
    private int Threshold => options?.RepeatWarningThreshold ?? HostRuntimeOptions.DefaultRepeatThreshold;
    private volatile int _seriesThreshold;
    public string? Warning => _seriesThreshold == Threshold ? _warning : null;
    private static readonly Regex Poll = new(@"(?:^|[\s_/-])(poll|status|wait|watch|sleep|start-sleep|get-process|restart|restart-service|tasklist|ping|tail|ps|pty_read)(?:$|[\s_-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal void Reset()
    {
        _last.Clear();
        _warning = null;
        _scope = null;
    }

    internal async Task<string?> ObserveAsync(string tool, string args, string result, ToolContext context,
        GitWorkspace? workspace, CancellationToken token)
    {
        if (context.Failure == ToolFailure.Denied ||
            context.Failure == ToolFailure.None && !result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
        {
            Reset();
            return null;
        }
        try
        {
            if (context.WorkDir is {} dir && workspace != null && !Ignored(tool, args))
            {
                var files = await workspace.ProgressStampAsync(dir, token);
                if (files != null) return Record($"{context.TaskId}\n{dir}", tool, args, result, files);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or OperationCanceledException)
        {
            // An unavailable snapshot is not evidence that the workspace stayed unchanged.
        }
        Reset();
        return null;
    }

    internal static bool Ignored(string tool, string args)
    {
        if (Poll.IsMatch(tool)) return true;
        using var document = ToolArguments.Parse(args);
        return Poll.IsMatch(ToolArguments.GetString(document, "command") ?? "") ||
            Poll.IsMatch(ToolArguments.GetString(document, "action") ?? "") ||
            ToolArguments.GetString(document, "mode") == "detach";
    }

    internal string? Record(string task, string tool, string args, string result, string files)
    {
        var scope = task + "\n" + files;
        var threshold = Threshold;
        if (_scope != scope || _seriesThreshold != threshold) Reset();
        _seriesThreshold = threshold;
        _scope = scope;
        if (_warning != null) return null;
        using var document = ToolArguments.Parse(args);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) Canonical(document.RootElement, json);
        var clean = SecretRedactor.Redact(result.Trim());
        var bytes = Encoding.UTF8.GetBytes(tool + "\n" + Encoding.UTF8.GetString(buffer.ToArray()) + "\n" + clean);
        var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
        _last.Add(new(fingerprint, $"{tool} — {clean[..Math.Min(180, clean.Length)]}"));
        var cycleWindow = threshold * 2;
        if (_last.Count > cycleWindow) _last.RemoveAt(0);

        var same = _last.Count >= threshold && _last.TakeLast(threshold).All(a => a.Fingerprint == fingerprint);
        var alternating = _last.Count == cycleWindow && Enumerable.Range(2, cycleWindow - 2)
            .All(i => _last[i].Fingerprint == _last[i - 2].Fingerprint);
        if (!same && !alternating) return null;

        var samples = string.Join("\n", _last.TakeLast(same ? 1 : 2).Select(a => a.Sample));
        var pattern = same ? "Одинаковых ошибок" : "Циклов из двух ошибок";
        _warning = $"{pattern} без видимых изменений файлов — {threshold}. Проверьте подход.\n{samples}";
        return _warning;
    }

    private static void Canonical(JsonElement value, Utf8JsonWriter writer)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Canonical(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Canonical(item, writer);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
