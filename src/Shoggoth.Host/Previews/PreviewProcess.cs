using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Shoggoth.Host.Previews;

internal sealed class PreviewProcess(string root, int preferredPort)
{
    internal sealed record Lease(Guid Id, LaunchKey Key, int Pid, long StartedUtc, int Port, bool Service);
    private static readonly HttpClient Probe = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(1), MaxResponseContentBufferSize = 16384 };

    private static string Url(int port) => $"http://127.0.0.1:{port}";
    private string DirectoryFor(Guid id) => Path.Combine(root, id.ToString("N"));

    private static readonly HashSet<int> Reserved = [];

    private static int ReservePort(int preferred)
    {
        // Do not hand the same preferred port to two builds before either has started listening.
        lock (Reserved)
        {
            var port = ChoosePort(preferred);
            while (!Reserved.Add(port)) port = ChoosePort(0);
            return port;
        }
    }

    private static int ChoosePort(int preferred)
    {
        using var listener = new TcpListener(IPAddress.Loopback, preferred);
        try { listener.Start(); }
        catch (SocketException) when (preferred != 0) { return ChoosePort(0); }
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> IsReadyAsync(Lease lease, CancellationToken token)
    {
        try
        {
            using var response = await Probe.GetAsync(Url(lease.Port) + "/health", token);
            if (!response.IsSuccessStatusCode) return false;
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return body.RootElement.ValueKind == JsonValueKind.Object &&
                body.RootElement.TryGetProperty("previewId", out var id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() == lease.Id.ToString("N");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { return false; }
    }

    public async Task RunAsync(LaunchKey key, LaunchRecipe recipe, string workDir,
        Action<string> ready, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        var id = Guid.NewGuid();
        var dir = Directory.CreateDirectory(DirectoryFor(id)).FullName;
        var port = ReservePort(preferredPort);
        try { await ExecuteAsync(key, recipe, workDir, ready, token, id, dir, port); }
        finally
        {
            lock (Reserved) Reserved.Remove(port);
        }
    }

    private static async Task ExecuteAsync(LaunchKey key, LaunchRecipe recipe, string workDir,
        Action<string> ready, CancellationToken token, Guid id, string dir, int port)
    {
        var info = new ProcessStartInfo(recipe.Command[0])
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in recipe.Command.Skip(1)) info.ArgumentList.Add(arg);
        var env = info.Environment;
        env["PORT"] = port.ToString();
        env["ASPNETCORE_URLS"] = Url(port);
        env["SHOGGOTH_PREVIEW_ID"] = id.ToString("N");
        env["SHOGGOTH_TASK_ID"] = key.TaskId;
        env["SHOGGOTH_PROJECT_ID"] = key.Project;
        env["SHOGGOTH_AGENT_ID"] = key.Agent;
        env["SHOGGOTH_PREVIEW_DATA"] = dir;
        env["Shoggoth__RepoRoot"] = workDir;
        env["Shoggoth__DataDirectory"] = Path.Combine(dir, "data");
        env["Shoggoth__ConfigDirectory"] = Path.Combine(dir, "config");
        env["Shoggoth__WorkspaceDirectory"] = Path.Combine(dir, "workspaces");
        env["TEMP"] = env["TMP"] = env["TMPDIR"] = Directory.CreateDirectory(Path.Combine(dir, "temp")).FullName;
        using var process = new Process { StartInfo = info };
        string? lastLine = null;
        void Output(object sender, DataReceivedEventArgs args)
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                Volatile.Write(ref lastLine, args.Data[..Math.Min(400, args.Data.Length)]);
        }
        process.ErrorDataReceived += Output;
        process.OutputDataReceived += Output;
        var started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new InvalidOperationException("Не удалось запустить процесс.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // A short build may already have exited. Only live processes need a recovery record.
            if (process.HasExited && !recipe.Service)
            {
                if (process.ExitCode != 0) throw new InvalidOperationException($"Код завершения {process.ExitCode}.");
                return;
            }
            var lease = new Lease(id, key, process.Id, process.StartTime.ToUniversalTime().Ticks, port, recipe.Service);
            Shoggoth.Core.IO.AtomicFile.WriteAllText(dir + ".json", JsonSerializer.Serialize(lease));
            if (recipe.Service)
            {
                var timer = Stopwatch.StartNew();
                while (true)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException($"Процесс завершился до готовности ({process.ExitCode}). {lastLine}");
                    if (await IsReadyAsync(lease, token) && !process.HasExited) break;
                    if (timer.Elapsed.TotalSeconds >= recipe.StartupSeconds)
                        throw new TimeoutException($"Не подтверждён /health на порту {port}. {lastLine}");
                    await Task.Delay(180, token);
                }
                ready(Url(port));
            }
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException($"Код завершения {process.ExitCode}. {lastLine}");
        }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            Cleanup(dir);
        }
    }

    private static void Cleanup(string dir)
    {
        // Only generated directories that belong to this gateway are ever removed.
        if (Directory.Exists(dir) && !File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            Directory.Delete(dir, recursive: true);
        File.Delete(dir + ".json");
    }

    public static IEnumerable<Lease> Restore(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            Lease? lease;
            try { lease = JsonSerializer.Deserialize<Lease>(File.ReadAllText(file)); }
            catch (Exception ex) when (ex is JsonException or IOException) { continue; }
            if (lease != null && lease.Id == id && lease.Key != null && lease.Port is > 0 and <= 65535)
                yield return lease;
        }
    }

    // A surviving process is observed only. A recycled PID must never authorize termination.
    public async Task ObserveAsync(Lease lease, Action<string> ready, CancellationToken token)
    {
        Process process;
        try { process = Process.GetProcessById(lease.Pid); }
        catch (ArgumentException) { Cleanup(DirectoryFor(lease.Id)); return; }
        using (process)
        {
            if (process.StartTime.ToUniversalTime().Ticks == lease.StartedUtc)
            {
                while (lease.Service && !process.HasExited)
                {
                    if (await IsReadyAsync(lease, token)) { ready(Url(lease.Port)); break; }
                    await Task.Delay(1000, token);
                }
                await process.WaitForExitAsync(token);
            }
        }
        Cleanup(DirectoryFor(lease.Id));
    }
}
