using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Shoggoth.Core.SelfBuild;
using Shoggoth.Infrastructure.SelfBuild;

namespace Shoggoth.Launcher;

/// <summary>
/// Лаунчер (аналог QwenPlayground.Launcher): точка входа для человека.
/// Запускает/останавливает watchdog (который надзирает за хостом), ручная
/// пересборка (тот же конвейер, что и rebuild_harness, но без квоты тишины —
/// человек решает), журнал сборок, статус (версия/watchdog/хост/health).
/// Хост живёт в run/<id>, указатель — run/current.txt (pointer-layout, §17.2).
/// </summary>
public partial class MainWindow : Window
{
    private const string HostUrl = "http://localhost:5080";
    private const string HealthUrl = HostUrl + "/health";
    private const string WatchdogProcessName = "Shoggoth.Watchdog";
    private const string HostProcessName = "Shoggoth.Host";

    private readonly string _repoRoot;
    private readonly string _runDir;
    private readonly HttpClient _health = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _pollTimer;
    private Process? _watchdog;
    private bool _rebuilding;

    public MainWindow()
    {
        InitializeComponent();

        _repoRoot = FindRepoRoot()
            ?? throw new InvalidOperationException("Корень репозитория не найден (шёл вверх от каталога лаунчера)");
        _runDir = Path.Combine(_repoRoot, "run");

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pollTimer.Tick += async (_, _) => await PollStatusAsync();
        _pollTimer.Start();

        Loaded += async (_, _) =>
        {
            await PollStatusAsync();
            await RefreshResourcesAsync();
        };
        Closing += (_, _) => _pollTimer.Stop();

        Log($"Репозиторий: {_repoRoot}");
        Log($"Run-каталог: {_runDir}");
    }

    // ── Кнопки ────────────────────────────────────────────────────────────

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (IsProcessRunning(WatchdogProcessName))
        {
            Log("Watchdog уже запущен (из нашего run-каталога)");
            return;
        }

        var watchdogExe = Path.Combine(_runDir, "watchdog", "Shoggoth.Watchdog.exe");
        if (!File.Exists(watchdogExe))
        {
            Log($"Watchdog не найден: {watchdogExe} — выполни tools\\bootstrap.ps1");
            return;
        }

        var startInfo = new ProcessStartInfo(watchdogExe, $"--run-dir \"{_runDir}\"")
        {
            WorkingDirectory = _runDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.EnvironmentVariables["ASPNETCORE_URLS"] = HostUrl;

        try
        {
            _watchdog = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Log($"Не удалось запустить watchdog: {ex.Message}");
            return;
        }

        if (_watchdog is null)
        {
            Log("Не удалось запустить watchdog");
            return;
        }

        _watchdog.EnableRaisingEvents = true;
        _watchdog.OutputDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        _watchdog.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        _watchdog.BeginOutputReadLine();
        _watchdog.BeginErrorReadLine();
        _watchdog.Exited += (_, _) => Dispatcher.BeginInvoke(() => Log("Watchdog завершился"));

        Log($"Watchdog запущен (pid {_watchdog.Id}), хост будет на {HostUrl}");
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        // Сначала watchdog (иначе он воскресит хост), потом хост.
        // Оба — с фильтром по пути: чужие чекауты репозитория с тем же именем
        // процесса не затрагиваются (волна 2, P3-18: watchdog чинился наполовину).
        KillProcesses(WatchdogProcessName, _runDir);
        KillProcesses(HostProcessName, _runDir);
        Log("Остановлено (watchdog + хост)");
    }

    private async void Rebuild_Click(object sender, RoutedEventArgs e)
    {
        if (_rebuilding)
        {
            return;
        }

        _rebuilding = true;
        RebuildButton.IsEnabled = false;
        try
        {
            Log("=== Пересборка (ручная, без квоты тишины) ===");
            var service = new RebuildService(_repoRoot, _runDir, new ProcessRunner(log: Log));
            var result = await service.RebuildAsync();

            if (result.Success)
            {
                Log($"=== Пересборка успешна: {result.VersionId} ===");
                if (IsProcessRunning(HostProcessName))
                {
                    var answer = MessageBox.Show(this,
                        "Пересборка успешна. Перезапустить хост сейчас? " +
                        "(watchdog подхватит новую версию по pointer)",
                        "Shoggoth", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer == MessageBoxResult.Yes)
                    {
                        KillProcesses(HostProcessName, _runDir);
                        Log("Хост остановлен — watchdog поднимет новую версию");
                    }
                }
            }
            else
            {
                Log($"=== Пересборка провалена: {result.Message} ===");
            }
        }
        catch (Exception ex)
        {
            Log($"=== Исключение пересборки: {ex.Message} ===");
        }
        finally
        {
            _rebuilding = false;
            RebuildButton.IsEnabled = true;
        }
    }

    private void Journal_Click(object sender, RoutedEventArgs e)
    {
        var entries = BuildJournal.Read(_runDir);
        if (entries.Count == 0)
        {
            Log("Журнал сборок пуст");
            return;
        }

        Log($"--- Журнал сборок (последние {Math.Min(entries.Count, 10)} из {entries.Count}) ---");
        foreach (var entry in entries.TakeLast(10))
        {
            Log($"{entry.Timestamp:yyyy-MM-dd HH:mm:ss}  {entry.Id}  {entry.Status}");
        }
    }

    /// <summary>Открыть UI хоста в браузере (когда сервер запущен — не надо копипастить адрес).</summary>
    private void Browser_Click(object sender, RoutedEventArgs e)
    {
        if (!IsProcessRunning(HostProcessName))
        {
            Log($"Хост не запущен — адрес будет {HostUrl} после запуска");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(HostUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"Не удалось открыть браузер: {ex.Message} (адрес: {HostUrl})");
        }
    }

    // ── Внешние ресурсы (QP-паттерн external/: юзер качает сам или кнопкой) ──

    private bool _chromiumInstalling;

    private async Task RefreshResourcesAsync()
    {
        ChromiumStatus.Text = DetectChromium();
        GitStatus.Text = "проверяю…";
        GitStatus.Text = await DetectGitAsync();
    }

    /// <summary>
    /// Статус Chromium для браузера агентов (BROWSER.md): bundled-браузеры
    /// Playwright в стандартном месте (%LOCALAPPDATA%\ms-playwright) + наличие
    /// системного Edge (фолбэк channel msedge — ноль скачиваний).
    /// </summary>
    private string DetectChromium()
    {
        string? chromium = null;
        var msPlaywright = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ms-playwright");
        if (Directory.Exists(msPlaywright))
        {
            // По номеру сборки (chromium-1234), а не по строке: ordinal-сортировка
            // поставила бы chromium-999 выше chromium-1234.
            chromium = Directory.EnumerateDirectories(msPlaywright, "chromium-*")
                .OrderByDescending(BuildNumber)
                .ThenByDescending(candidate => candidate, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        var parts = new List<string>
        {
            chromium is null
                ? "не установлен"
                : $"установен ({Path.GetFileName(chromium)})",
        };

        if (FindEdge() is not null)
        {
            parts.Add("системный Edge есть — channel msedge работает без скачиваний");
        }

        return string.Join("; ", parts);
    }

    /// <summary>Номер сборки из имени каталога Playwright (chromium-1234 → 1234); 0 — не парсится.</summary>
    private static long BuildNumber(string directory)
    {
        var name = Path.GetFileName(directory);
        const string prefix = "chromium-";
        return name.Length > prefix.Length
            && long.TryParse(name[prefix.Length..], out var build)
                ? build
                : 0;
    }

    private static string? FindEdge()
    {
        foreach (var programFiles in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        })
        {
            var candidate = Path.Combine(programFiles, @"Microsoft\Edge\Application\msedge.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<string> DetectGitAsync()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "--version")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return "не найден";
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output.Trim() : "не найден";
        }
        catch (Exception ex) when (ex is Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return "не найден";
        }
    }

    /// <summary>
    /// Установка bundled Chromium официальным инсталлером Playwright
    /// (playwright.ps1 install chromium — скрипт копируется в bin лаунчера
    /// вместе с Microsoft.Playwright.dll). Вывод инсталлера — в лог-бокс.
    /// </summary>
    private async void InstallChromium_Click(object sender, RoutedEventArgs e)
    {
        if (_chromiumInstalling)
        {
            return;
        }

        _chromiumInstalling = true;
        InstallChromiumButton.IsEnabled = false;
        try
        {
            var script = Path.Combine(AppContext.BaseDirectory, "playwright.ps1");
            if (!File.Exists(script))
            {
                Log("playwright.ps1 не найден в каталоге лаунчера — пересобери решение");
                return;
            }

            Log("=== Установка Chromium (playwright install chromium, ~150 МБ) ===");
            var psi = new ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" install chromium")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                Log("Не удалось запустить инсталлер");
                return;
            }

            process.OutputDataReceived += (_, args) =>
            {
                if (args.Data is not null)
                {
                    Log(args.Data);
                }
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is not null)
                {
                    Log(args.Data);
                }
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync();
            // Ограниченный перегруз ждёт drain асинхронных читателей —
            // последние строки лога инсталлера попадают в LogBox (перегруз
            // без параметров flush не гарантирует).
            process.WaitForExit(5000);

            Log(process.ExitCode == 0
                ? "=== Chromium установлен ==="
                : $"=== Инсталлер завершился с кодом {process.ExitCode} ===");
            ChromiumStatus.Text = DetectChromium();
        }
        catch (Exception ex)
        {
            Log($"=== Исключение установки Chromium: {ex.Message} ===");
        }
        finally
        {
            _chromiumInstalling = false;
            InstallChromiumButton.IsEnabled = true;
        }
    }

    private void GitDocs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://git-scm.com/downloads")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log($"Не удалось открыть ссылку: {ex.Message}");
        }
    }

    // ── Статус ────────────────────────────────────────────────────────────

    private async Task PollStatusAsync()
    {
        // current.txt может быть занят/повреждён — лаунчер не должен падать
        // в async-таймере (волна 2, P3-18).
        string? version;
        try
        {
            version = VersionPointer.Read(_runDir);
        }
        catch
        {
            version = null;
        }

        // Последняя стабильная версия (цель отката watchdog'а) — best-effort.
        string? stable;
        try
        {
            stable = LastGoodPointer.Read(_runDir);
        }
        catch
        {
            stable = null;
        }

        var watchdogRunning = IsProcessRunning(WatchdogProcessName);
        var hostRunning = IsProcessRunning(HostProcessName);
        var health = "—";

        if (hostRunning)
        {
            try
            {
                var response = await _health.GetAsync(HealthUrl);
                health = response.IsSuccessStatusCode ? "ok" : $"http {(int)response.StatusCode}";
            }
            catch
            {
                health = "недоступен";
            }
        }

        StatusText.Text =
            $"Версия: {version ?? "—"}   |   Стабильная: {stable ?? "—"}   |   " +
            $"Watchdog: {(watchdogRunning ? "запущен" : "остановлен")}   |   " +
            $"Хост: {(hostRunning ? "запущен" : "остановлен")}   |   Health: {health}";
    }

    // ── Утилиты ───────────────────────────────────────────────────────────

    /// <summary>Сообщение об ошибке из глобального обработчика (App.xaml.cs, M-17).</summary>
    internal void ReportError(string message) => Log(message);

    private void Log(string message)
    {
        void Append()
        {
            LogBox.AppendText(message + Environment.NewLine);
            LogBox.ScrollToEnd();
        }

        if (Dispatcher.CheckAccess())
        {
            Append();
        }
        else
        {
            Dispatcher.BeginInvoke(Append);
        }
    }

    /// <summary>
    /// D-16 (волна 4): «процесс запущен» — только из НАШЕГО run-каталога.
    /// Раньше считались любые процессы с тем же именем: чужой чекаут репозитория
    /// блокировал запуск («Watchdog уже запущен») и показывал ложный статус.
    /// Асимметрия с KillProcesses (фильтр по префиксу пути) устранена.
    /// </summary>
    private bool IsProcessRunning(string name)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                string? path;
                try
                {
                    path = process.MainModule?.FileName;
                }
                catch
                {
                    path = null; // нет прав / чужой пользователь — не наш
                }

                if (path is not null
                    && path.StartsWith(_runDir, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    /// <summary>
    /// Убить процессы по имени. С executablePathPrefix — только те, чей путь
    /// начинается с префикса (наш run-каталог): чужие чекауты репозитория
    /// с тем же именем процесса не затрагиваются.
    /// </summary>
    private static void KillProcesses(string name, string? executablePathPrefix = null)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (executablePathPrefix is not null)
                {
                    string? path;
                    try
                    {
                        path = process.MainModule?.FileName;
                    }
                    catch
                    {
                        path = null; // чужой процесс / нет прав — не наше, пропускаем
                    }

                    if (path is null
                        || !path.StartsWith(executablePathPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                process.Kill();
            }
            catch
            {
                // уже мёртв / нет прав — не критично
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.EnumerateFiles("*.slnx").Any() || dir.EnumerateFiles("*.sln").Any())
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}