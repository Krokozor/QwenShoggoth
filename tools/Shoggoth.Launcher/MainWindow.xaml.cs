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

        Loaded += async (_, _) => await PollStatusAsync();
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