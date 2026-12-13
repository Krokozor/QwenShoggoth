using Shoggoth.Core.Agents;
using Shoggoth.Core.Browser;
using Shoggoth.Infrastructure.Browser;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Live-smoke браузерной подсистемы на настоящем Playwright (BROWSER.md волна 1:
/// «live-smoke за флагом, в гейте не гоняется» — паттерн QP live-тестов).
///
/// Запуск: SHOGGOTH_BROWSER_LIVE=1 dotnet test --filter BrowserLiveSmoke
/// Требует: браузер (на Windows — системный Edge через channel msedge,
/// ноль скачиваний) и интернет. Без флага тест молча пропускается.
/// </summary>
public class BrowserLiveSmokeTests
{
    private const string EnvFlag = "SHOGGOTH_BROWSER_LIVE";

    [Fact]
    public async Task Live_NavigateScreenshotExtract()
    {
        if (Environment.GetEnvironmentVariable(EnvFlag) != "1")
        {
            return; // гейт: live-smoke не часть тест-гейта
        }

        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_browser_live_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var config = new BrowserConfig
            {
                Headless = true,
                Channel = OperatingSystem.IsWindows() ? "msedge" : null,
            };
            await using var hub = new PlaywrightBrowserHub(config, root);
            var agent = AgentId.New();

            // Ленивый спавн вкладки без операции (кнопка «открыть браузер» в UI).
            var ensured = await hub.EnsurePageAsync(agent);
            Assert.NotNull(ensured);
            Assert.True(hub.HasPage(agent));

            var nav = await hub.NavigateAsync(agent, "https://example.com/", BrowserNavAction.Goto);
            Assert.True(nav.Ok, nav.Error);
            Assert.Contains("example.com", nav.Value!.Url);

            var shot = await hub.ScreenshotAsync(agent, fullPage: false);
            Assert.True(shot.Ok, shot.Error);
            Assert.True(shot.Value!.Length > 100, "скриншот пуст");

            var text = await hub.ExtractTextAsync(agent);
            Assert.True(text.Ok, text.Error);
            Assert.False(string.IsNullOrWhiteSpace(text.Value), "текст страницы пуст");

            // Вкладка переиспользуется между вызовами (ленивый спавн, §4.3).
            var nav2 = await hub.NavigateAsync(agent, "https://example.com/", BrowserNavAction.Reload);
            Assert.True(nav2.Ok, nav2.Error);

            // Волна 2: evaluate — выражение вычисляется, результат строкой.
            var eval = await hub.EvaluateAsync(agent, "1 + 1");
            Assert.True(eval.Ok, eval.Error);
            Assert.Equal("2", eval.Value);

            // Волна 2: find — «Example» есть на example.com.
            var find = await hub.FindAsync(agent, "Example", jump: false);
            Assert.True(find.Ok, find.Error);
            Assert.NotEmpty(find.Value!);

            // Волна 2: tabs — list/new/switch.
            var tabs1 = await hub.TabsAsync(agent, "list", null, null);
            Assert.True(tabs1.Ok, tabs1.Error);
            Assert.Single(tabs1.Value!);

            var tabsNew = await hub.TabsAsync(agent, "new", null, "about:blank");
            Assert.True(tabsNew.Ok, tabsNew.Error);
            Assert.Equal(2, tabsNew.Value!.Count);

            var tabsSwitch = await hub.TabsAsync(agent, "switch", 0, null);
            Assert.True(tabsSwitch.Ok, tabsSwitch.Error);
            Assert.True(tabsSwitch.Value![0].Active);

            var tabsClose = await hub.TabsAsync(agent, "close", 1, null);
            Assert.True(tabsClose.Ok, tabsClose.Error);
            Assert.Single(tabsClose.Value!);

            // Волна 2: console/network — буферы читаются (могут быть пусты).
            var console = await hub.ConsoleAsync(agent, 10);
            Assert.True(console.Ok, console.Error);
            var network = await hub.NetworkAsync(agent, 10);
            Assert.True(network.Ok, network.Error);
            Assert.NotEmpty(network.Value!); // навигация как минимум один запрос дала

            await hub.ClosePageAsync(agent);
            Assert.False(hub.IsGuarded(agent));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    /// <summary>
    /// Headed-регресс (2026-12-13): закрытие стартовой вкладки persistent-контекста
    /// в headed-режиме роняет Chromium (последняя вкладка → процесс на выходе),
    /// следующий Target.createTarget отвечает "Failed to open a new tab". Хаб не
    /// должен закрывать стартовые вкладки; EnsurePage обязан работать с первого
    /// раза. Требует десктоп-сессию (headed) — поэтому под тем же live-флагом.
    /// </summary>
    [Fact]
    public async Task Live_Headed_EnsurePage_WorksOnFirstTry()
    {
        if (Environment.GetEnvironmentVariable(EnvFlag) != "1")
        {
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_browser_headed_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var config = new BrowserConfig { Headless = false };
            await using var hub = new PlaywrightBrowserHub(config, root);
            var agent = AgentId.New();

            var info = await hub.EnsurePageAsync(agent);
            Assert.NotNull(info);
            Assert.True(hub.HasPage(agent));

            // Второй вызов — вкладка переиспользуется, контекст жив (не «залип»).
            var info2 = await hub.EnsurePageAsync(agent);
            Assert.NotNull(info2);
            Assert.True(hub.HasPage(agent));

            await hub.ClosePageAsync(agent);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task Live_GuardBlocksNothingAtHubLevel_ToolsGuard()
    {
        // Гард — политика тулз (мутящие отклоняются), не хаба: хаб лишь хранит
        // флаг. Проверяем механику флага на живом хабе.
        if (Environment.GetEnvironmentVariable(EnvFlag) != "1")
        {
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_browser_guard_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var config = new BrowserConfig
            {
                Headless = true,
                Channel = OperatingSystem.IsWindows() ? "msedge" : null,
            };
            await using var hub = new PlaywrightBrowserHub(config, root);
            var agent = AgentId.New();

            Assert.False(hub.IsGuarded(agent));
            hub.SetGuarded(agent, true);
            Assert.True(hub.IsGuarded(agent));
            hub.SetGuarded(agent, false);
            Assert.False(hub.IsGuarded(agent));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task Live_Navigation_RaisesNavigatedEvent()
    {
        // BROWSER.md §7.3: хаб эмитит Navigated при смене url (журнал
        // browser.navigated, ре-рендер ноды 🌐). Событие приходит после
        // освобождения гейта — подписчик может дёрнуть хаб обратно.
        if (Environment.GetEnvironmentVariable(EnvFlag) != "1")
        {
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_browser_nav_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var config = new BrowserConfig
            {
                Headless = true,
                Channel = OperatingSystem.IsWindows() ? "msedge" : null,
            };
            await using var hub = new PlaywrightBrowserHub(config, root);
            var agent = AgentId.New();
            var events = new List<BrowserHubEvent>();
            hub.Changed += events.Add;

            var nav = await hub.NavigateAsync(agent, "https://example.com/", BrowserNavAction.Goto);
            Assert.True(nav.Ok, nav.Error);

            var navigated = events.FirstOrDefault(e =>
                e.Kind == BrowserHubEventKind.Navigated
                && e.AgentId == agent
                && e.Url.Contains("example.com", StringComparison.Ordinal));
            Assert.NotNull(navigated);
            Assert.False(string.IsNullOrWhiteSpace(navigated!.Title));

            // Reload без смены url — Navigated не эмитится (url не изменился).
            events.Clear();
            var reload = await hub.NavigateAsync(agent, null, BrowserNavAction.Reload);
            Assert.True(reload.Ok, reload.Error);
            Assert.DoesNotContain(events, e => e.Kind == BrowserHubEventKind.Navigated);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    /// <summary>
    /// Acceptance волны 2 (BROWSER.md): скачанный файл ложится в «помойку»
    /// агента (resolver → downloads/), browser_download отдаёт путь и размер.
    /// End-to-end: навигация на файл с attachment-disposition → Download-событие
    /// → SaveAs → DownloadAsync.
    /// </summary>
    [Fact]
    public async Task Live_Download_SavesToAgentJunk()
    {
        if (Environment.GetEnvironmentVariable(EnvFlag) != "1")
        {
            return;
        }

        var root = Path.Combine(
            Path.GetTempPath(), "shoggoth_browser_dl_" + Guid.NewGuid().ToString("N")[..8]);
        var junk = Path.Combine(root, "downloads");
        try
        {
            var config = new BrowserConfig
            {
                Headless = true,
                Channel = OperatingSystem.IsWindows() ? "msedge" : null,
            };
            await using var hub = new PlaywrightBrowserHub(config, root)
            {
                DownloadsDirResolver = _ => junk,
            };
            var agent = AgentId.New();

            // Навигация на файл с attachment-disposition запускает скачивание;
            // сама навигация может «упасть в таймаут» — это не важно, важен
            // Download-event.
            _ = await hub.NavigateAsync(
                agent,
                "https://speed.cloudflare.com/__down?bytes=1000",
                BrowserNavAction.Goto);

            var download = await hub.DownloadAsync(agent, 20_000);
            Assert.True(download.Ok, download.Error);
            Assert.True(File.Exists(download.Value!.Path), "файл не сохранён");
            Assert.True(new FileInfo(download.Value.Path).Length > 0, "файл пустой");
            Assert.StartsWith(junk, download.Value.Path, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }
}