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
    private bool _updatingFromGit;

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
        // Браузер агентов: если Chromium стоит в external/ms-playwright
        // (кнопка «Установить Chromium»), хост найдёт его через эту
        // переменную — watchdog наследует окружение и передаёт хосту.
        // Условность важна: если браузер в стандартном месте, переменную
        // не ставим, иначе Playwright смотрел бы только туда. Проверяем
        // наличие самой сборки chromium-*, а не просто каталога: упавшая
        // установка оставляет пустой external/ms-playwright, и переменная
        // лишила бы хост браузера в стандартном месте.
        if (Directory.Exists(ExternalBrowsersDir)
            && Directory.EnumerateDirectories(ExternalBrowsersDir, "chromium-*").Any())
        {
            startInfo.EnvironmentVariables["PLAYWRIGHT_BROWSERS_PATH"] = ExternalBrowsersDir;
        }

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
        await RunRebuildAsync("Пересборка (ручная, без квоты тишины)");
    }

    /// <summary>Общий конвейер пересборки: кнопка «Пересобрать» и «Скачать с гита».</summary>
    private async Task RunRebuildAsync(string header)
    {
        if (_rebuilding)
        {
            return;
        }

        _rebuilding = true;
        RebuildButton.IsEnabled = false;
        // git pull во время сборки поменял бы дерево исходников под компилятором —
        // кнопка обновления выключена, пока идёт пересборка.
        UpdateGitButton.IsEnabled = false;
        try
        {
            Log($"=== {header} ===");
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
            UpdateGitButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// «Скачать с гита»: проект постоянно обновляется — тянем свежий код
    /// (git pull --ff-only текущей ветки) и пересобираем харнесс. Локальные
    /// правки в tracked-файлах блокируют pull — требуем чистое дерево.
    /// Лаунчер/watchdog так не обновляются (run\launcher занят запущенным
    /// exe) — для них bootstrap после остановки.
    /// </summary>
    private async void UpdateFromGit_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingFromGit)
        {
            return;
        }

        if (_rebuilding)
        {
            Log("=== Идёт пересборка — дождись её окончания, потом обновляй с гита ===");
            return;
        }

        _updatingFromGit = true;
        UpdateGitButton.IsEnabled = false;
        // Пересборка во время pull собрала бы половину старого и половину нового
        // кода — кнопка пересборки выключена, пока идёт обновление.
        RebuildButton.IsEnabled = false;
        try
        {
            Log("=== Обновление с гита ===");

            var (_, status) = await RunGitAsync("status --porcelain --untracked-files=no");
            if (!string.IsNullOrWhiteSpace(status))
            {
                Log("Есть незакоммиченные изменения в tracked-файлах — закоммить или откати, потом повтори:");
                foreach (var line in status.Split('\n').Take(10))
                {
                    Log("  " + line.TrimEnd());
                }
                return;
            }

            var (_, branch) = await RunGitAsync("rev-parse --abbrev-ref HEAD");
            Log($"Ветка: {branch.Trim()}");

            var (exitCode, output) = await RunGitAsync("pull --ff-only");
            foreach (var line in output.Split('\n'))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    Log(line.TrimEnd());
                }
            }

            if (exitCode != 0)
            {
                Log("=== Pull не удался (ветка разошлась с origin или нет сети?) — разберись вручную ===");
                return;
            }

            Log("=== Код обновлён ===");
            var answer = MessageBox.Show(this,
                "Код обновлён. Пересобрать харнесс сейчас?\n" +
                "(лаунчер и watchdog так не обновляются — для них bootstrap.ps1 после остановки)",
                "Shoggoth", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                await RunRebuildAsync("Пересборка после обновления с гита");
            }
        }
        catch (Exception ex)
        {
            Log($"=== Исключение обновления: {ex.Message} ===");
        }
        finally
        {
            _updatingFromGit = false;
            UpdateGitButton.IsEnabled = true;
            RebuildButton.IsEnabled = true;
        }
    }

    /// <summary>Запуск git в корне репозитория; возвращает (exitCode, stdout+stderr).</summary>
    private async Task<(int ExitCode, string Output)> RunGitAsync(string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = _repoRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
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

    /// <summary>
    /// Браузеры Playwright в external/ (конвенция репозитория: лаунчер
    /// размещает внешние ресурсы здесь). На диске C: может не хватить места
    /// под ~300 МБ дистрибутив + распаковку — тогда установка падает с ENOSPC.
    /// </summary>
    private string ExternalBrowsersDir => Path.Combine(_repoRoot, "external", "ms-playwright");

    /// <summary>Каталоги поиска Chromium: сначала external/, потом стандартный.</summary>
    private IEnumerable<string> BrowserDirs
    {
        get
        {
            yield return ExternalBrowsersDir;
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ms-playwright");
        }
    }

    private async Task RefreshResourcesAsync()
    {
        RefreshChromium();
        GitStatus.Text = "проверяю…";
        GitStatus.Text = await DetectGitAsync();
    }

    /// <summary>
    /// Статус + кнопка Chromium по факту: установленная сборка меняет
    /// состояние кнопки («✔ Установлен», выключена — ставить нечего).
    /// Вызывается при загрузке, после установки и в poll-таймере —
    /// ручная установка (playwright install вручную) тоже видна.
    /// </summary>
    private void RefreshChromium()
    {
        var (text, installed) = DetectChromium();
        ChromiumStatus.Text = text;

        if (_chromiumInstalling)
        {
            return; // идёт установка — кнопку не трогаем (её состояние задаёт InstallChromium_Click)
        }

        InstallChromiumButton.Content = installed
            ? "✔ Chromium установлен"
            : "⬇ Установить Chromium";
        InstallChromiumButton.IsEnabled = !installed;
    }

    /// <summary>
    /// Статус Chromium для браузера агентов (BROWSER.md): bundled-браузеры
    /// Playwright — в external/ms-playwright (наш) или стандартном месте
    /// (%LOCALAPPDATA%\ms-playwright) + наличие системного Edge
    /// (фолбэк channel msedge — ноль скачиваний).
    /// </summary>
    private (string Text, bool Installed) DetectChromium()
    {
        string? chromium = null;
        foreach (var msPlaywright in BrowserDirs)
        {
            if (!Directory.Exists(msPlaywright))
            {
                continue;
            }

            // По номеру сборки (chromium-1234), а не по строке: ordinal-сортировка
            // поставила бы chromium-999 выше chromium-1234.
            chromium = Directory.EnumerateDirectories(msPlaywright, "chromium-*")
                .OrderByDescending(BuildNumber)
                .ThenByDescending(candidate => candidate, StringComparer.Ordinal)
                .FirstOrDefault();
            if (chromium is not null)
            {
                break;
            }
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

        return (string.Join("; ", parts), chromium is not null);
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
        InstallChromiumButton.Content = "⏳ Устанавливается…";
        try
        {
            var script = Path.Combine(AppContext.BaseDirectory, "playwright.ps1");
            if (!File.Exists(script))
            {
                Log("playwright.ps1 не найден в каталоге лаунчера — пересобери решение");
                return;
            }

            Log("=== Установка Chromium (playwright install chromium, ~300 МБ) ===");
            var psi = new ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" install chromium")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            // Браузеры — в external/ms-playwright: стандартное место на C:
            // может быть забито (ENOSPC при скачке/распаковке). Хост найдёт
            // браузер через PLAYWRIGHT_BROWSERS_PATH (прокидывается в Start_Click).
            psi.EnvironmentVariables["PLAYWRIGHT_BROWSERS_PATH"] = ExternalBrowsersDir;
            // Скачка идёт во временный каталог (os.tmpdir → playwright-download-*),
            // и на забитом C: она умрёт с ENOSPC даже при куче места на V:.
            // Гоним TMP/TEMP в external/.tmp (Node на Windows читает оба).
            var downloadTmp = Path.Combine(_repoRoot, "external", ".tmp");
            Directory.CreateDirectory(downloadTmp);
            psi.EnvironmentVariables["TMP"] = downloadTmp;
            psi.EnvironmentVariables["TEMP"] = downloadTmp;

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
        }
        catch (Exception ex)
        {
            Log($"=== Исключение установки Chromium: {ex.Message} ===");
        }
        finally
        {
            _chromiumInstalling = false;
            RefreshChromium(); // статус + состояние кнопки по факту (успех/провал/исключение)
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

        // Chromium ставится и не только кнопкой (playwright install вручную) —
        // poll раз в 5 с держит статус и состояние кнопки в актуальном виде.
        RefreshChromium();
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