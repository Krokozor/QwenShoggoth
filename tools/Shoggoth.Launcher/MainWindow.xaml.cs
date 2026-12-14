using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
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

    private static readonly Brush ProgressBrush =
        new SolidColorBrush(Color.FromRgb(0x4f, 0x8c, 0xff));

    private static readonly Brush MutedBrush =
        new SolidColorBrush(Color.FromRgb(0x9a, 0xa0, 0xa8));

    private static readonly Brush SuccessBrush =
        new SolidColorBrush(Color.FromRgb(0x5c, 0xbc, 0x6a));

    private static readonly Brush FailBrush =
        new SolidColorBrush(Color.FromRgb(0xe5, 0x6b, 0x6b));

    private readonly string _repoRoot;
    private readonly string _runDir;
    private readonly HttpClient _health = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _tickTimer;
    private Process? _watchdog;
    private bool _rebuilding;
    private bool _updatingFromGit;

    private enum GitAction { None, Pull, ConvertZip }
    private GitAction _gitAction;
    private string ConversionScript => Path.Combine(_repoRoot, "tools", "Convert-ZipToGit.ps1");

    // Прогресс длительных операций (пересборка, установка Chromium): таймер
    // тикает раз в секунду и обновляет «прошло мм:сс», пока что-то идёт.
    private DateTime _rebuildStartedUtc;
    private DateTime _chromiumStartedUtc;
    private string _chromiumStatus = "запуск инсталлера…";
    private Process? _chromiumProcess;
    private readonly DispatcherTimer _hideBuildProgressTimer;

    public MainWindow()
    {
        InitializeComponent();

        _repoRoot = FindRepoRoot()
            ?? throw new InvalidOperationException("Корень репозитория не найден (шёл вверх от каталога лаунчера)");
        _runDir = Path.Combine(_repoRoot, "run");

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pollTimer.Tick += async (_, _) => await PollStatusAsync();
        _pollTimer.Start();

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += (_, _) => UpdateElapsed();

        // Финальное состояние панели прогресса показываем 8 с, затем прячем.
        _hideBuildProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _hideBuildProgressTimer.Tick += (_, _) =>
        {
            _hideBuildProgressTimer.Stop();
            BuildProgressPanel.Visibility = Visibility.Collapsed;
        };

        Loaded += async (_, _) =>
        {
            await PollStatusAsync();
            await RefreshResourcesAsync();
        };
        Closing += (_, _) =>
        {
            _pollTimer.Stop();
            _tickTimer.Stop();
            _hideBuildProgressTimer.Stop();
        };

        RunLog("лаунчер запущен");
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
        var watchdogPid = _watchdog.Id;
        _watchdog.OutputDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        _watchdog.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        _watchdog.BeginOutputReadLine();
        _watchdog.BeginErrorReadLine();
        _watchdog.Exited += (_, _) =>
        {
            RunLog($"watchdog завершился (pid {watchdogPid})");
            Dispatcher.BeginInvoke(() => Log("Watchdog завершился"));
        };

        RunLog($"watchdog запущен (pid {watchdogPid})");
        Log($"Watchdog запущен (pid {watchdogPid}), хост будет на {HostUrl}");
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        // Сначала watchdog (иначе он воскресит хост), потом хост.
        // Оба — с фильтром по пути: чужие чекауты репозитория с тем же именем
        // процесса не затрагиваются (волна 2, P3-18: watchdog чинился наполовину).
        KillProcesses(WatchdogProcessName, _runDir);
        KillProcesses(HostProcessName, _runDir);
        RunLog("остановка: watchdog + хост убиты пользователем");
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
        _rebuildStartedUtc = DateTime.UtcNow;
        _hideBuildProgressTimer.Stop();
        RebuildButton.IsEnabled = false;
        // git pull во время сборки поменял бы дерево исходников под компилятором —
        // кнопка обновления выключена, пока идёт пересборка.
        RefreshGitButton();
        ShowBuildProgress("Пересборка…", "ожидание");
        _tickTimer.Start();
        try
        {
            Log($"=== {header} ===");
            RunLog($"пересборка: {header}");
            var service = new RebuildService(_repoRoot, _runDir, new ProcessRunner(log: Log))
            {
                // Колбэк приходит из потоков пула (чтение пайпов тест-гейта) —
                // маршалим в UI-поток.
                OnProgress = progress => Dispatcher.BeginInvoke(() => RenderRebuildProgress(progress)),
            };
            var result = await service.RebuildAsync();

            if (result.Success)
            {
                Log($"=== Пересборка успешна: {result.VersionId} ===");
                RunLog($"пересборка: успех, версия {result.VersionId}");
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
                RunLog($"пересборка: провал — {result.Message}");
            }
        }
        catch (Exception ex)
        {
            Log($"=== Исключение пересборки: {ex.Message} ===");
            RunLog($"пересборка: исключение — {ex.Message}");
        }
        finally
        {
            _rebuilding = false;
            UpdateTickTimer();
            RebuildButton.IsEnabled = true;
            RefreshGitButton();
        }
    }

    // ── Прогресс пересборки ───────────────────────────────────────────────

    /// <summary>Показать панель прогресса с начальным состоянием.</summary>
    private void ShowBuildProgress(string stage, string detail)
    {
        BuildProgressPanel.Visibility = Visibility.Visible;
        BuildStageText.Text = stage;
        BuildDetailText.Text = detail;
        BuildElapsedText.Text = string.Empty;
        BuildProgressBar.IsIndeterminate = true;
        BuildProgressBar.Value = 0;
        BuildProgressBar.Foreground = ProgressBrush;
    }

    /// <summary>Отрисовать снимок прогресса от RebuildService (стадия + счётчики тестов).</summary>
    private void RenderRebuildProgress(RebuildProgress progress)
    {
        BuildProgressPanel.Visibility = Visibility.Visible;
        BuildStageText.Text = progress.Stage switch
        {
            RebuildStage.Snapshot => "📸 Снапшот дерева исходников…",
            RebuildStage.Build => "🔨 Сборка (dotnet publish)…",
            RebuildStage.TestGate => "🧪 Тест-гейт…",
            RebuildStage.TestRetry => "🧪 Тест-гейт (повторный прогон)…",
            RebuildStage.Deploy => "🚀 Деплой (pointer + журнал)…",
            RebuildStage.Done => "✅ Готово",
            RebuildStage.Failed => "❌ Провалено",
            _ => progress.Stage.ToString(),
        };

        var detail = progress.Detail ?? string.Empty;
        if (progress.Passed is not null)
        {
            var counters = $"пройдено: {progress.Passed}";
            if (progress.Failed is > 0)
            {
                counters += $" · провалено: {progress.Failed}";
            }

            if (progress.Skipped is > 0)
            {
                counters += $" · пропущено: {progress.Skipped}";
            }

            if (progress.Total is not null)
            {
                counters += $" · всего: {progress.Total}";
            }

            if (progress.AssembliesDone is not null)
            {
                counters += $" · сборок: {progress.AssembliesDone}";
            }

            detail = detail.Length > 0 ? $"{detail} — {counters}" : counters;
        }

        BuildDetailText.Text = detail;

        if (progress.Stage is RebuildStage.Done or RebuildStage.Failed)
        {
            BuildProgressBar.IsIndeterminate = false;
            BuildProgressBar.Value = progress.Stage == RebuildStage.Done ? 100 : 0;
            if (progress.Stage == RebuildStage.Failed)
            {
                BuildProgressBar.Foreground = System.Windows.Media.Brushes.IndianRed;
            }

            ScheduleHideBuildProgress();
        }
    }

    /// <summary>
    /// Финальное состояние панели показываем 8 секунд (результат виден),
    /// затем прячем — «последняя сборка» живёт отдельной строкой статуса.
    /// Новая пересборка отменяет отложенное скрытие.
    /// </summary>
    private void ScheduleHideBuildProgress() => _hideBuildProgressTimer.Start();

    /// <summary>
    /// «Скачать с гита»: проект постоянно обновляется — тянем свежий код
    /// (git pull --ff-only текущей ветки) и пересобираем харнесс. Локальные
    /// правки в tracked-файлах блокируют pull — требуем чистое дерево.
    /// Лаунчер/watchdog так не обновляются (run\launcher занят запущенным
    /// exe) — для них bootstrap после остановки.
    /// </summary>
    private async void UpdateFromGit_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingFromGit || _gitAction == GitAction.None)
        {
            return;
        }

        if (_rebuilding)
        {
            Log("=== Идёт пересборка — дождись её окончания, потом обновляй с гита ===");
            return;
        }

        var action = _gitAction;
        _updatingFromGit = true;
        RefreshGitButton();
        // Пересборка во время pull собрала бы половину старого и половину нового
        // кода — кнопка пересборки выключена, пока идёт обновление.
        RebuildButton.IsEnabled = false;
        try
        {
            // Если после запуска состояние .git изменилось, сначала обновляем действие кнопки.
            await RefreshGitStatusAsync();
            if (!IsLoaded || action != _gitAction)
            {
                return;
            }

            if (action == GitAction.ConvertZip)
            {
                StartZipConversion();
                return;
            }

            Log("=== Обновление с гита ===");
            RunLog("git update: старт");

            var (statusExit, status) = await RunGitAsync("status --porcelain --untracked-files=no");
            if (statusExit != 0)
            {
                // Сам git упал (не репозиторий / нет git / …) — это НЕ
                // «незакоммиченные изменения»: раньше ошибка git печаталась
                // как список правок и юзер не мог понять, что не так.
                Log($"git status не сработал (код {statusExit}):");
                foreach (var line in status.Split('\n').Take(5))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        Log("  " + line.TrimEnd());
                    }
                }

                Log("=== Похоже, папка не git-репозиторий (ZIP вместо clone?) — так обновиться не получится ===");
                RunLog($"git update: отменён — git status не сработал (код {statusExit})");
                return;
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                Log("Есть незакоммиченные изменения в tracked-файлах — закоммить или откати, потом повтори:");
                foreach (var line in status.Split('\n').Take(10))
                {
                    Log("  " + line.TrimEnd());
                }

                RunLog("git update: отменён — незакоммиченные изменения");
                return;
            }

            var (branchExit, branch) = await RunGitAsync("rev-parse --abbrev-ref HEAD");
            if (branchExit != 0)
            {
                Log($"=== Не удалось определить ветку (код {branchExit}) — обнови вручную ===");
                RunLog("git update: отменён — ветка не определена");
                return;
            }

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
                RunLog("git update: pull не удался");
                return;
            }

            Log("=== Код обновлён ===");
            RunLog("git update: код обновлён");
            var answer = MessageBox.Show(this,
                "Код обновлён. Пересобрать харнесс сейчас?\n" +
                "(лаунчер и watchdog так не обновляются — для них bootstrap.ps1 после остановки)",
                "Shoggoth", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                await RunRebuildAsync("Пересборка после обновления с гита");
            }
        }
        catch (Win32Exception) when (action == GitAction.Pull)
        {
            // git не найден в PATH — process.Start() бросает Win32Exception.
            Log("=== git не найден в PATH — установи git (кнопка «Инструкция») и перезапусти лаунчер ===");
            RunLog("git update: отменён — git не найден");
        }
        catch (Exception ex)
        {
            Log($"=== Исключение обновления: {ex.Message} ===");
        }
        finally
        {
            _updatingFromGit = false;
            RefreshGitButton();
            RebuildButton.IsEnabled = true;
        }
    }

    private void StartZipConversion()
    {
        if (_chromiumInstalling)
        {
            Log("Дождитесь завершения установки Chromium.");
            return;
        }

        if (IsProcessRunning(WatchdogProcessName) || IsProcessRunning(HostProcessName))
        {
            Log("Сначала нажмите «Остановить». После остановки хоста и watchdog повторите переход на Git.");
            return;
        }

        var parent = Directory.GetParent(_repoRoot)
            ?? throw new InvalidOperationException("Для перехода на Git требуется отдельная папка Shoggoth.");
        var answer = MessageBox.Show(this,
            $"Установка из ZIP\n{_repoRoot}\n\n" +
            "Лаунчер закроется. Скрипт скачает ветку main из github.com/Krokozor/QwenShoggoth " +
            "и подготовит новую версию в соседней папке.\n\n" +
            "Проекты и настройки сохранятся. Старая папка останется рядом как резервная копия. " +
            "Потребуется место для обеих копий.\n\nПерейти на Git?",
            "Shoggoth — переход на Git", MessageBoxButton.OKCancel, MessageBoxImage.Question,
            MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        // После выхода лаунчера скрипт переименует старую папку. Текущий каталог
        // дочернего процесса должен находиться за её пределами.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = parent.FullName,
            UseShellExecute = false,
            ArgumentList =
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ConversionScript,
                "-RepoRoot", _repoRoot, "-LauncherPid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                "-Interactive"
            }
        };
        ClearGitOverrides(start);
        using var conversion = Process.Start(start)
            ?? throw new InvalidOperationException("Не удалось запустить переход на Git.");
        Close();
    }

    // При запуске из git hook переменные указывают на чужой репозиторий.
    private static void ClearGitOverrides(ProcessStartInfo start)
    {
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_CEILING_DIRECTORIES",
            "GIT_PREFIX", "GIT_NAMESPACE", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT" })
        {
            start.Environment.Remove(key);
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
        ClearGitOverrides(process.StartInfo);
        process.StartInfo.Environment["GIT_CEILING_DIRECTORIES"] = Directory.GetParent(_repoRoot)?.FullName;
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
        await RefreshGitStatusAsync();
    }

    private void RefreshGitButton()
    {
        UpdateGitButton.Content = _gitAction == GitAction.ConvertZip ? "Перейти на Git…" : "⬇ Скачать с гита";
        UpdateGitButton.IsEnabled = _gitAction != GitAction.None && !_rebuilding && !_updatingFromGit
            && !(_gitAction == GitAction.ConvertZip && _chromiumInstalling);
    }

    private async Task RefreshGitStatusAsync()
    {
        var version = await DetectGitAsync();
        _gitAction = GitAction.None;
        if (version is null)
        {
            GitStatus.Text = "Git не найден. Установите Git и перезапустите лаунчер.";
        }
        else if (Path.Exists(Path.Combine(_repoRoot, ".git")))
        {
            // Корень worktree с файлом .git тоже поддерживается. У корня --show-prefix пуст.
            var (exitCode, output) = await RunGitAsync("rev-parse --is-inside-work-tree --show-prefix");
            if (exitCode == 0 && output.Trim() == "true")
            {
                _gitAction = GitAction.Pull;
            }

            GitStatus.Text = _gitAction == GitAction.Pull
                ? version
                : $"{version} — не удалось проверить репозиторий. Проверьте .git и права доступа.";
        }
        else if (File.Exists(ConversionScript) && File.Exists(Path.Combine(_repoRoot, "Shoggoth.slnx")))
        {
            _gitAction = GitAction.ConvertZip;
            GitStatus.Text = $"{version} — установка из ZIP. Для обновлений нажмите «Перейти на Git…».";
        }
        else
        {
            GitStatus.Text = $"{version} — установка из ZIP без файлов перехода на Git. Нужен git clone.";
        }

        RefreshGitButton();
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

    private static async Task<string?> DetectGitAsync()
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
                return null;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (Exception ex) when (ex is Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Установка bundled Chromium официальным инсталлером Playwright
    /// (playwright.ps1 install chromium — скрипт копируется в bin лаунчера
    /// вместе с Microsoft.Playwright.dll). Вывод инсталлера — в лог-бокс;
    /// строки прогресса (проценты скачивания) разбираются в прогресс-бар.
    /// </summary>
    private async void InstallChromium_Click(object sender, RoutedEventArgs e)
    {
        if (_chromiumInstalling)
        {
            return;
        }

        _chromiumInstalling = true;
        RefreshGitButton();
        InstallChromiumButton.IsEnabled = false;
        InstallChromiumButton.Content = "⏳ Устанавливается…";
        CancelChromiumButton.Visibility = Visibility.Visible;
        ChromiumInstallProgress.Visibility = Visibility.Visible;
        ChromiumInstallBar.IsIndeterminate = true;
        ChromiumInstallBar.Value = 0;
        _chromiumStatus = "запуск инсталлера…";
        _chromiumStartedUtc = DateTime.UtcNow;
        RenderChromiumStatus();
        UpdateTickTimer();
        try
        {
            var script = Path.Combine(AppContext.BaseDirectory, "playwright.ps1");
            if (!File.Exists(script))
            {
                Log("playwright.ps1 не найден в каталоге лаунчера — пересобери решение");
                return;
            }

            Log("=== Установка Chromium (playwright install chromium, ~300 МБ) ===");
            RunLog("установка Chromium: старт");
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
            _chromiumProcess = process;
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
                    ParseChromiumProgress(args.Data);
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
            RunLog(process.ExitCode == 0
                ? "установка Chromium: успех"
                : $"установка Chromium: код выхода {process.ExitCode}");
        }
        catch (Exception ex)
        {
            Log($"=== Исключение установки Chromium: {ex.Message} ===");
            RunLog($"установка Chromium: исключение — {ex.Message}");
        }
        finally
        {
            _chromiumProcess = null;
            _chromiumInstalling = false;
            RefreshGitButton();
            CancelChromiumButton.Visibility = Visibility.Collapsed;
            ChromiumInstallProgress.Visibility = Visibility.Collapsed;
            UpdateTickTimer();
            RefreshChromium(); // статус + состояние кнопки по факту (успех/провал/исключение)
        }
    }

    /// <summary>
    /// Отмена установки: убиваем дерево (powershell → node → playwright).
    /// В external/ может остаться недокачанный каталог chromium-*: если после
    /// отмены браузер не заведётся — удали его и установи заново.
    /// </summary>
    private void CancelChromium_Click(object sender, RoutedEventArgs e)
    {
        var process = _chromiumProcess;
        if (process is null || process.HasExited)
        {
            return;
        }

        Log("Отмена установки Chromium — дерево процессов инсталлера убивается");
        RunLog("установка Chromium: отменена пользователем");
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // уже мёртв — не критично
        }
    }

    /// <summary>
    /// Разбор строки вывода playwright: прогресс-бар пишется через \r и ANSI-
    /// escape'ы, в пайпе прилетает кучей в одной «строке». Чистим escape'ы,
    /// режем по \r/\n, берём последний процент — «45% of 112Mb» → 45%.
    /// Строк без процента («Downloading Chromium …») показываем как есть.
    /// </summary>
    private void ParseChromiumProgress(string raw)
    {
        // OutputDataReceived приходит из потоков пула — обновления контролов
        // только через UI-поток (Log это делает сам, здесь — свои бары/тексты).
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ParseChromiumProgress(raw));
            return;
        }

        foreach (var segment in raw.Split('\r', '\n'))
        {
            var text = ChromiumAnsi.Replace(segment, string.Empty).Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var percents = ChromiumPercent.Matches(text);
            if (percents.Count > 0)
            {
                var value = double.Parse(
                    percents[^1].Groups[1].Value, CultureInfo.InvariantCulture);
                ChromiumInstallBar.IsIndeterminate = false;
                ChromiumInstallBar.Maximum = 100;
                ChromiumInstallBar.Value = Math.Clamp(value, 0, 100);
                var size = ChromiumSize.Match(text);
                _chromiumStatus = size.Success
                    ? $"скачивание: {value:0.#}% из {size.Groups[1].Value} {size.Groups[2].Value}"
                    : $"скачивание: {value:0.#}%";
                RenderChromiumStatus();
                continue;
            }

            _chromiumStatus = text.Length > 140 ? text[..140] + "…" : text;
            RenderChromiumStatus();
        }
    }

    private static readonly Regex ChromiumAnsi = new(
        @"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)",
        RegexOptions.Compiled);

    private static readonly Regex ChromiumPercent = new(
        @"(\d+(?:[.,]\d+)?)\s*%", RegexOptions.Compiled);

    private static readonly Regex ChromiumSize = new(
        @"(\d+(?:[.,]\d+)?)\s*([KMGT]?i?B)\b", RegexOptions.Compiled);

    private void RenderChromiumStatus()
    {
        ChromiumInstallText.Text =
            $"{_chromiumStatus}  ({FormatElapsed(DateTime.UtcNow - _chromiumStartedUtc)})";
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

        // Последняя сборка — строкой под статусом (паттерн QP: видно исход
        // прошлой самосборки, не открывая журнал).
        var (lastText, lastBrush) = LastBuildInfo();
        LastBuildText.Text = lastText;
        LastBuildText.Foreground = lastBrush;

        // Chromium ставится и не только кнопкой (playwright install вручную) —
        // poll раз в 5 с держит статус и состояние кнопки в актуальном виде.
        RefreshChromium();
    }

    /// <summary>
    /// «Последняя сборка: &lt;id&gt; — &lt;статус&gt;» из журнала (run/journal.json).
    /// Журнал может быть занят/бит — best-effort, пустая строка в случае чего.
    /// </summary>
    private (string Text, Brush Brush) LastBuildInfo()
    {
        try
        {
            var last = BuildJournal.Read(_runDir).LastOrDefault();
            if (last is null)
            {
                return ("Сборок ещё не было", MutedBrush);
            }

            var description = last.Status switch
            {
                BuildStatus.Deployed => "задеплоена ✔",
                BuildStatus.FailedBuild => "сборка провалена ✘",
                BuildStatus.FailedTests => "тесты провалены ✘",
                BuildStatus.FailedGate => "квота тишины ✘",
                _ => last.Status.ToString(),
            };
            var brush = last.Status == BuildStatus.Deployed ? SuccessBrush : FailBrush;
            return ($"Последняя сборка: {last.Id} — {description}", brush);
        }
        catch
        {
            return (string.Empty, MutedBrush);
        }
    }

    // ── Утилиты ───────────────────────────────────────────────────────────

    /// <summary>Сообщение об ошибке из глобального обработчика (App.xaml.cs, M-17).</summary>
    internal void ReportError(string message) => Log(message);

    /// <summary>
    /// run/launcher.log — паттерн QP: ключевые события (старт/финал пересборки,
    /// установка Chromium, остановка) остаются после закрытия окна. Best-effort:
    /// ошибка логирования лаунчер не ломает.
    /// </summary>
    private void RunLog(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(_runDir, "launcher.log"),
                $"[{DateTime.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // лог — best-effort
        }
    }

    /// <summary>Тикер идёт, пока идёт хоть одна длительная операция.</summary>
    private void UpdateTickTimer()
    {
        if (_rebuilding || _chromiumInstalling)
        {
            _tickTimer.Start();
        }
        else
        {
            _tickTimer.Stop();
        }
    }

    private void UpdateElapsed()
    {
        if (_rebuilding)
        {
            BuildElapsedText.Text = $"прошло {FormatElapsed(DateTime.UtcNow - _rebuildStartedUtc)}";
        }

        if (_chromiumInstalling)
        {
            RenderChromiumStatus();
        }
    }

    /// <summary>Прошедшее время: «мм:сс», а для долгих операций — «ч:мм:сс».</summary>
    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed:mm\\:ss}"
            : elapsed.ToString(@"mm\:ss");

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
        // Распакованный ZIP может лежать внутри другого клона с собственным решением.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Shoggoth.slnx")))
            {
                return dir.FullName;
            }
        }

        return null;
    }
}