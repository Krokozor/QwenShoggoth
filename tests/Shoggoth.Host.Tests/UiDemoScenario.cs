using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using Shoggoth.Host.Components;

namespace Shoggoth.Host.Tests;

public sealed class UiDemoScenario
{
    private sealed class BrowserFactAttribute : FactAttribute
    {
        public BrowserFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SHOGGOTH_UI_HOST")))
                Skip = "Set SHOGGOTH_UI_HOST to a published Shoggoth.Host.dll and install Playwright Chromium.";
        }
    }

    [BrowserFact]
    public async Task Dashboard_PriorityKeepsFailureUntilNextAttempt()
    {
        var dll = Path.GetFullPath(Environment.GetEnvironmentVariable("SHOGGOTH_UI_HOST")!);
        var sha = FileVersionInfo.GetVersionInfo(dll).ProductVersion!.Split('+').Last();
        var output = Path.GetFullPath(Environment.GetEnvironmentVariable("SHOGGOTH_UI_OUTPUT") ??
            Path.Combine(Path.GetTempPath(), $"dashboard-{Guid.NewGuid():N}.zip"));
        var temp = Directory.CreateTempSubdirectory("shoggoth-demo-");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var mock = builder.Build();
        mock.MapGet("/v1/models", () => Results.Ok(new { data = new[] { new { id = "synthetic" } } }));
        mock.MapPost("/v1/chat/completions", () => Results.BadRequest(new { error = new { message = "Synthetic failure" } }));
        await mock.StartAsync();
        using var host = StartHost(dll, temp.FullName, mock.Urls.Single(), out var listening);
        try
        {
            using var api = new HttpClient { BaseAddress = new Uri(await listening.WaitAsync(TimeSpan.FromSeconds(35))) };
            await SeedAsync(api);
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Headless = true, ExecutablePath = Environment.GetEnvironmentVariable("SHOGGOTH_UI_CHROMIUM")
            });
            var context = await browser.NewContextAsync(new() { BaseURL = api.BaseAddress.AbsoluteUri, Locale = "ru-RU" });
            await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true });
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(15000);
            var failure = page.Locator("tr").Filter(new() { HasText = "Разобрать сбой" })
                .Filter(new() { HasText = "T-1" });
            const string action = "Установить приоритет 8, затем изменить описание задачи T-1";
            const string expected = "Строка сбоя остаётся после смены приоритета и исчезает после изменения описания";
            var before = Array.Empty<byte>();
            string stage = "Исходная строка сбоя";
            try
            {
                await page.GotoAsync("/dashboard");
                await failure.WaitForAsync();
                before = await page.ScreenshotAsync();
                stage = "Смена приоритета";
                await failure.GetByRole(AriaRole.Link, new() { Name = "T-1" }).ClickAsync();
                await page.GetByLabel("Приоритет (больше = выше)").FillAsync("8");
                await page.GetByRole(AriaRole.Button, new() { Name = "Сохранить", Exact = true }).ClickAsync();
                await page.GetByText("Задача обновлена.").WaitForAsync();
                var board = await api.GetFromJsonAsync<JsonElement>("/api/board");
                Assert.Equal(8, board[0].GetProperty("priority").GetInt32());
                await page.GotoAsync("/dashboard");
                await failure.WaitForAsync();
                Assert.Equal(1, await failure.CountAsync());

                stage = "Новая попытка";
                (await api.PutAsJsonAsync("/api/board/T-1/description", new { text = "New attempt" })).EnsureSuccessStatusCode();
                await page.GotoAsync("/dashboard");
                await page.GetByRole(AriaRole.Heading, new() { Name = "Дашборд" }).WaitForAsync();
                Assert.Equal(0, await failure.CountAsync());
                var run = new UiRun(sha, action, expected, "Строки сбоя T-1 — 1 → 1 → 0", true);
                File.WriteAllBytes(output, UiEvidence.Pack(run, before, await page.ScreenshotAsync(), null));
                await context.Tracing.StopAsync();
            }
            catch (Exception ex)
            {
                var trace = Path.Combine(temp.FullName, "trace.zip");
                await context.Tracing.StopAsync(new() { Path = trace });
                var after = await page.ScreenshotAsync();
                var run = new UiRun(sha, action, expected, $"{stage} — {ex.Message[..Math.Min(1200, ex.Message.Length)]}", false);
                File.WriteAllBytes(output, UiEvidence.Pack(run, before.Length > 0 ? before : after, after, File.ReadAllBytes(trace)));
                throw;
            }

            await page.GotoAsync("/tasks/T-1");
            await page.Locator("summary").Filter(new() { HasText = "Демонстрация UI" }).ClickAsync();
            await page.Locator("input[type=file][accept='.zip']").SetInputFilesAsync(output);
            await page.GetByText("Строки сбоя T-1").WaitForAsync();
            await page.ReloadAsync();
            await page.GetByText("Строки сбоя T-1").WaitForAsync(new() { State = WaitForSelectorState.Attached });
            Assert.Equal(2, await page.Locator("img[download], a[download] img").CountAsync());
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync();
            temp.Delete(true);
        }
    }

    private static async Task SeedAsync(HttpClient client)
    {
        async Task<JsonElement> Post(string url, object body)
        {
            var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var project = await Post("/api/projects", new { name = "Synthetic QA" });
        await Post($"/api/projects/{project.GetProperty("id").GetString()}/switch", new { });
        await Post("/api/board", new { title = "Priority check", priority = 1, acceptanceCriteria = "Failure remains visible" });
        await Post("/api/board/T-1/move", new { status = "InProgress" });
        var worker = await Post("/api/agents", new { profileId = "worker", name = "Test", persistent = true });
        await Post("/api/board/T-1/assign", new { agent = worker.GetProperty("id").GetString() });
    }

    private static Process StartHost(string dll, string root, string mock, out Task<string> listening)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(dll)!,
            ArgumentList =
            {
                dll, "--urls", "http://127.0.0.1:0", "--Shoggoth:RepoRoot", root,
                "--Shoggoth:DataDirectory", Path.Combine(root, "data"),
                "--Shoggoth:WorkspaceDirectory", Path.Combine(root, "workspaces"),
                "--Shoggoth:ConfigDirectory", Directory.CreateDirectory(Path.Combine(root, "config")).FullName,
                "--Shoggoth:ServerUrl", mock + "/v1"
            }
        };
        var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        listening = address.Task;
        var host = new Process { StartInfo = info };
        host.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not { } line) return;
            var url = Regex.Match(line, @"Now listening on: (http://127\.0\.0\.1:\d+)");
            if (url.Success) address.TrySetResult(url.Groups[1].Value);
        };
        host.Start();
        host.BeginOutputReadLine();
        return host;
    }
}
