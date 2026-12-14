using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;

namespace Shoggoth.Core.Tests;

public sealed class ZipMigrationTests : IDisposable
{
    private const string Origin = "https://github.com/Krokozor/QwenShoggoth.git";
    private const string Script = "tools/Convert-ZipToGit.ps1";
    private const string Worker = "config/profiles/worker.json";
    private const string LocalWorker = "config/profiles.local/worker.json";
    private const string Custom = """{"id":"worker","name":"custom"}""";
    private const string Default = """{"id":"worker","name":"new"}""";
    private const string Bootstrap = """
        $ErrorActionPreference = 'Stop'
        [IO.File]::WriteAllText($env:QS_TEST_BOOTSTRAP, 'started')
        $run = Join-Path (Split-Path -Parent $PSScriptRoot) 'run'
        foreach ($item in 'launcher/Shoggoth.Launcher.exe','watchdog/Shoggoth.Watchdog.exe','v1/Shoggoth.Host.exe') {
            $file = Join-Path $run $item
            [IO.Directory]::CreateDirectory((Split-Path -Parent $file)) | Out-Null
            [IO.File]::WriteAllText($file, 'test')
        }
        [IO.File]::WriteAllText((Join-Path $run 'current.txt'), 'v1')
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("shoggoth-zip-").FullName;
    // Пути вне локальной ANSI-кодировки ломают создание ярлыка через WScript.Shell.
    private string Install => Path.Combine(_root, "Проекты LLM 中文", "QwenShoggoth-main");
    private string Remote => Path.Combine(_root, "upstream");
    private string Parent => Path.GetDirectoryName(Install)!;
    private string BuildMarker => Path.Combine(_root, "bootstrap.started");

    [Fact]
    public async Task Convert_InsideParentRepository_OnlyConvertsUntrackedZip()
    {
        if (!OperatingSystem.IsWindows()) return;
        CreateZip();
        await CreateRemote(Bootstrap);
        await Git(Parent, "init", "-b", "main");
        await Git(Parent, "add", "QwenShoggoth-main/Shoggoth.slnx");
        Assert.NotEqual(0, (await ConvertAsync()).Exit);
        Assert.False(File.Exists(BuildMarker));
        AssertOriginal(Install);

        await Git(Parent, "rm", "--cached", "QwenShoggoth-main/Shoggoth.slnx");
        var result = await ConvertAsync();
        Assert.True(result.Exit == 0, result.Output);
        Assert.Equal("", await Git(Parent, "remote"));
        Assert.Equal("origin", await Git(Install, "remote"));
    }

    [Fact]
    public async Task Convert_KeepsBackupAndLocalState_AndAllowsGitUpdates()
    {
        if (!OperatingSystem.IsWindows()) return;
        CreateZip();
        await CreateRemote(Bootstrap);

        var result = await ConvertAsync();

        Assert.True(result.Exit == 0, result.Output);
        var backup = Assert.Single(Directory.GetDirectories(Parent, "QwenShoggoth-main.backup-*"));
        AssertOriginal(backup);
        Assert.False(Path.Exists(Path.Combine(backup, ".git")));
        Assert.Equal("origin/main", await Git(Install, "rev-parse", "--abbrev-ref", "@{upstream}"));
        Assert.Equal(Origin, await Git(Install, "config", "--get", "remote.origin.url"));
        Assert.Equal("", await Git(Install, "status", "--porcelain", "--untracked-files=no"));
        Assert.Equal(Default, Read(Install, Worker));
        Assert.Equal(Custom, Read(Install, LocalWorker));
        Assert.Equal("v1", Read(Install, "run/current.txt"));
        Assert.True(File.Exists(Path.Combine(Install, "Shoggoth.lnk")));
        AssertLocalState(Install);

        // Следующее обновление с изменённым штатным профилем не затирает пользовательский.
        var updated = """{"id":"worker","name":"updated"}""";
        Write(Remote, Worker, updated);
        await CommitRemote("next");
        await Git(Install, "pull", "--ff-only");
        Assert.Equal(updated, Read(Install, Worker));
        Assert.Equal(Custom, Read(Install, LocalWorker));

        Assert.NotEqual(0, (await ConvertAsync()).Exit);
        Assert.Single(Directory.GetDirectories(Parent, "QwenShoggoth-main.backup-*"));
        AssertOriginal(backup);
        AssertLocalState(Install);
    }

    [Fact]
    public async Task Convert_FreshZipWithoutUserState_UsesNewProfiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        CreateZip(includeState: false);
        await CreateRemote(Bootstrap);

        var result = await ConvertAsync();

        Assert.True(result.Exit == 0, result.Output);
        Assert.Equal(Default, Read(Install, Worker));
        Assert.False(Directory.Exists(Path.Combine(Install, "config/profiles.local")));
    }

    [Theory]
    [InlineData("clone")]
    [InlineData("old-main")]
    [InlineData("build")]
    [InlineData("missing-artifacts")]
    [InlineData("git-file")]
    [InlineData("invalid-data")]
    [InlineData("switch")]
    public async Task Convert_OnFailure_DoesNotReplaceZip(string failure)
    {
        if (!OperatingSystem.IsWindows()) return;
        CreateZip();
        if (failure != "clone")
            await CreateRemote(failure switch
            {
                "build" => Bootstrap + "\nexit 7",
                "missing-artifacts" => Bootstrap.Replace("'v1/Shoggoth.Host.exe'", "'v1/other.exe'"),
                // Удерживаем файл в новой сборке открытым без FILE_SHARE_DELETE.
                "switch" => Bootstrap + "\n$global:lock = [IO.File]::OpenRead((Join-Path $run 'current.txt'))",
                _ => Bootstrap,
            }, includeScript: failure != "old-main");
        if (failure == "git-file") Write(Install, ".git", "gitdir: broken");
        if (failure == "invalid-data")
        {
            Directory.Move(Path.Combine(Install, "data"), Path.Combine(Install, "saved"));
            Write(Install, "data", "not a directory");
        }

        var result = await ConvertAsync();

        Assert.NotEqual(0, result.Exit);
        if (failure == "switch") Assert.Contains(".backup-", result.Output);
        Assert.Equal(failure is "build" or "missing-artifacts" or "switch" or "invalid-data", File.Exists(BuildMarker));
        if (failure == "invalid-data")
        {
            Assert.Equal("not a directory", Read(Install, "data"));
            Assert.Equal("old", Read(Install, "run/current.txt"));
            return;
        }
        AssertOriginal(Install);
        Assert.Empty(Directory.GetDirectories(Parent, "QwenShoggoth-main.backup-*"));
        if (failure == "git-file") Assert.Equal("gitdir: broken", Read(Install, ".git"));
        else Assert.False(Path.Exists(Path.Combine(Install, ".git")));
    }

    private void CreateZip(bool includeState = true, [CallerFilePath] string testFile = "")
    {
        Write(Install, "Shoggoth.slnx", "<Solution />");
        Write(Install, "bootstrap.bat", "@echo off");
        Write(Install, "tools/bootstrap.ps1", "exit 1");
        Write(Install, "run/current.txt", "old");
        var root = Path.GetFullPath("../..", Path.GetDirectoryName(testFile)!);
        File.Copy(Path.Combine(root, Script), Path.Combine(Install, Script));
        if (!includeState) return;
        Write(Install, Worker, Custom);
        Write(Install, "config/gateway.json", """{"Route":1}""");
        Write(Install, "data/projects/пример/state.json", """{"name":"state"}""");
        Write(Install, "external/ms-playwright/chromium-test/file", "browser");
    }

    private async Task CreateRemote(string bootstrap, bool includeScript = true)
    {
        Write(Remote, "Shoggoth.slnx", "<Solution />");
        Write(Remote, "bootstrap.bat", "@echo off");
        Write(Remote, "tools/bootstrap.ps1", bootstrap);
        if (includeScript) File.Copy(Path.Combine(Install, Script), Path.Combine(Remote, Script));
        Write(Remote, Worker, Default);
        await Git(Remote, "init", "-b", "main");
        await CommitRemote("init");
    }

    private async Task CommitRemote(string message)
    {
        await Git(Remote, "add", ".");
        await Git(Remote, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", message);
    }

    private static void AssertOriginal(string root)
    {
        Assert.Equal("old", Read(root, "run/current.txt"));
        Assert.Equal(Custom, Read(root, Worker));
        AssertLocalState(root);
    }

    private static void AssertLocalState(string root)
    {
        Assert.Equal("""{"Route":1}""", Read(root, "config/gateway.json"));
        Assert.Equal("""{"name":"state"}""", Read(root, "data/projects/пример/state.json"));
        Assert.Equal("browser", Read(root, "external/ms-playwright/chromium-test/file"));
    }

    private static void Write(string root, string name, string text)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Read(string root, string name) => File.ReadAllText(Path.Combine(root, name));

    private Task<(int Exit, string Output)> ConvertAsync() =>
        Run(Parent, "powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", Path.Combine(Install, Script), "-RepoRoot", Install);

    private async Task<string> Git(string dir, params string[] args)
    {
        var result = await Run(dir, "git", args);
        Assert.True(result.Exit == 0, result.Output);
        return result.Output.Trim();
    }

    private async Task<(int Exit, string Output)> Run(string dir, string program, params string[] args)
    {
        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        // Локальный origin только для дочернего процесса. Даже при ошибке подмены сеть запрещена.
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["QS_TEST_BOOTSTRAP"] = BuildMarker;
        info.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        info.Environment["GIT_CONFIG_COUNT"] = "1";
        info.Environment["GIT_CONFIG_KEY_0"] = $"url.{new Uri(Remote).AbsoluteUri}.insteadOf";
        info.Environment["GIT_CONFIG_VALUE_0"] = Origin;
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await stdout + await stderr);
    }

    public void Dispose()
    {
        var root = new DirectoryInfo(_root);
        if (!root.Exists || root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            || !root.Name.StartsWith("shoggoth-zip-", StringComparison.Ordinal) || root.LinkTarget != null) return;
        // Git помечает объекты только для чтения в Windows.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in root.EnumerateFiles("*", options))
            if (file.IsReadOnly) file.IsReadOnly = false;
        root.Delete(recursive: true);
    }
}
