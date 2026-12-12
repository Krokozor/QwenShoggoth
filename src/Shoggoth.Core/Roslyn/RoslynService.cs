using System.Text.RegularExpressions;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace Shoggoth.Core.Roslyn;

/// <summary>
/// Roslyn-представление ОДНОГО C#-проекта: солюшена (*.slnx/*.sln) или отдельного
/// csproj. Порт из QP (QwenPlayground.Core/Roslyn/RoslynService.cs) — все грабли
/// уже решены там (ROSLYN.md, DESIGN.md §17.3).
///
/// Зачем инстансов несколько (а не один на всё): MSBuildWorkspace очень тяжёлый
/// (загружает проект с метаданными сборок — сотни МБ), поэтому все C#-инструменты
/// обязаны ходить через общий кэш <see cref="ForProjectFile"/> и не создавать свои
/// экземпляры. Домашний (харнесс) инстанс — <see cref="Shared"/>: пинится, никогда
/// не Dispose'ится. Внешние — кэшируются по файлу проекта и освобождаются
/// <see cref="ForgetProjectFile"/>.
///
/// Инвалидация: изменение *.cs подменяет текст изменённых документов в живом
/// workspace (TryApplyChanges, без полной перезагрузки); изменение файла проекта
/// (slnx/sln/csproj) — полное OpenAsync. Состав солюшена сравнивается списком
/// путей, а не mtime (внешние генераторы не вызывают лишнюю перезагрузку).
///
/// Отличие от QP: домашний инстанс не строится из статического пути, а инициализируется
/// на старте <see cref="InitializeHome"/> (repoRoot вычисляет Program.cs — единый
/// источник истины). Ленивая загрузка: workspace грузится при первом
/// <see cref="GetSolutionAsync"/>, а не при инициализации.
/// </summary>
public sealed class RoslynService
{
    private static bool _locatorRegistered;

    // Домашний инстанс (солюшен харнесса): инициализируется InitializeHome на старте.
    private static RoslynService? _home;

    // Кэш внешних инстансов: полный путь файла проекта → инстанс. Дом в кэше не
    // живёт — он пинен и возвращается ForProjectFile напрямую.
    private static readonly Dictionary<string, RoslynService> _external =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _cacheLock = new();

    private readonly string _projectFile;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MSBuildWorkspace? _workspace;
    private Solution? _solution;
    private DateTime _loadedAt = DateTime.MinValue;
    // Множество путей проектов в солюшене (списком): детект «.sln перегенерирован,
    // но состав тот же» без полной перезагрузки.
    private string? _projectSetHash;

    /// <summary>
    /// Инициализировать домашний инстанс (солюшен харнесса). Вызывается один раз на
    /// старте (Program.cs, с <c>Path.Combine(repoRoot, "Shoggoth.slnx")</c>). Идемпотентна:
    /// повторный вызов не подменяет уже созданный инстанс.
    /// </summary>
    public static void InitializeHome(string solutionFile)
    {
        lock (_cacheLock)
        {
            _home ??= new RoslynService(solutionFile, pinned: true);
        }
    }

    /// <summary>
    /// Домашний инстанс. Бросает, если не инициализирован (InitializeHome на старте) —
    /// так ранняя ошибка видна сразу, а не тихий null-поиск проекта.
    /// </summary>
    public static RoslynService Shared =>
        _home ?? throw new InvalidOperationException(
            "RoslynService: домашний инстанс не инициализирован — вызовите " +
            "RoslynService.InitializeHome(solutionPath) на старте хоста.");

    /// <summary>Пинен ли инстанс (дом). Пиненные не освобождаются ForgetProjectFile.</summary>
    public bool Pinned { get; }

    /// <summary>Файл проекта, который грузит инстанс (*.slnx/*.sln/*.csproj), полный путь.</summary>
    public string ProjectFile => _projectFile;

    /// <summary>
    /// Инстанс для файла проекта (общий кэш). Домашний файл → <see cref="Shared"/>.
    /// </summary>
    public static RoslynService ForProjectFile(string projectFile)
    {
        var full = Path.GetFullPath(projectFile);
        if (_home is { } home && string.Equals(full, home.ProjectFile, StringComparison.OrdinalIgnoreCase))
        {
            return home;
        }
        lock (_cacheLock)
        {
            if (!_external.TryGetValue(full, out var service))
            {
                service = new RoslynService(full);
                _external[full] = service;
            }
            return service;
        }
    }

    /// <summary>
    /// Убрать инстанс из кэша и освободить workspace (csharp_untrack). Дождётся
    /// завершения вполёте-вызовов (гейт сериализует доступ). Дом не освобождается.
    /// </summary>
    public static void ForgetProjectFile(string projectFile)
    {
        var full = Path.GetFullPath(projectFile);
        if (_home is { } home && string.Equals(full, home.ProjectFile, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        RoslynService? service;
        lock (_cacheLock)
        {
            if (!_external.TryGetValue(full, out service))
            {
                return;
            }
            _external.Remove(full);
        }
        service.ReleaseWorkspace();
    }

    public RoslynService(string projectFile, bool pinned = false)
    {
        _projectFile = Path.GetFullPath(projectFile);
        Pinned = pinned;
    }

    public async Task<Solution> GetSolutionAsync(CancellationToken cancellationToken)
    {
        // Инстанс может дёргаться параллельно (сессии/субагенты в разных папках,
        // тесты xUnit гоняют классы параллельно): без гейта два вызова одновременно
        // ломаются на _workspace.Dispose() + OpenAsync.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_solution is null || ProjectsChangedSince(_loadedAt))
            {
                await OpenAsync(cancellationToken);
                return _solution!;
            }
            if (SourcesChangedSince(_loadedAt))
            {
                if (await TryApplyIncrementalAsync(cancellationToken))
                {
                    _loadedAt = DateTime.Now;
                }
                else
                {
                    await OpenAsync(cancellationToken);
                }
            }
            return _solution!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Применить externally-изменённый снапшот к живому workspace (инструменты
    /// rename/move). Вызывать ПОСЛЕ записи файлов на диск: _loadedAt=Now не даст
    /// следующему GetSolutionAsync делать лишний инкрементальный проход.
    /// </summary>
    public async Task ApplyChangesAsync(Solution solution, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_workspace is not null)
            {
                _workspace.TryApplyChanges(solution);
            }
            _solution = solution;
            _loadedAt = DateTime.Now;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Освободить workspace, дождавшись вполёте-вызовов (гейт). Инстанс остаётся в
    /// живом состоянии: следующий GetSolutionAsync загрузит проект заново.
    /// </summary>
    public void ReleaseWorkspace()
    {
        _gate.Wait();
        try
        {
            _workspace?.Dispose();
            _workspace = null;
            _solution = null;
            _loadedAt = DateTime.MinValue;
            _projectSetHash = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OpenAsync(CancellationToken cancellationToken)
    {
        EnsureLocator();
        _workspace?.Dispose();
        _workspace = MSBuildWorkspace.Create();
        // csproj без солюшена: OpenProjectAsync возвращает Project — берём его Solution
        // (однопроектный) — остальной код не различает.
        if (Path.GetExtension(_projectFile).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var project = await _workspace.OpenProjectAsync(_projectFile, cancellationToken: cancellationToken);
            _solution = project.Solution;
        }
        else
        {
            _solution = await _workspace.OpenSolutionAsync(_projectFile, cancellationToken: cancellationToken);
        }
        _loadedAt = DateTime.Now;
        _projectSetHash = ComputeProjectSetHash(_solution);
    }

    /// <summary>
    /// Инкрементальное обновление: подменяет текст изменившихся *.cs в живом workspace.
    /// Файл вне проекта или ошибка применения — false → полная перезагрузка.
    /// </summary>
    private async Task<bool> TryApplyIncrementalAsync(CancellationToken cancellationToken)
    {
        try
        {
            var changed = EnumerateSourceFiles()
                .Where(file => File.GetLastWriteTime(file) > _loadedAt)
                .ToList();
            if (changed.Count == 0)
            {
                return false;
            }

            var solution = _solution!;
            foreach (var path in changed)
            {
                var document = FindDocument(solution, path);
                if (document is null)
                {
                    return false;
                }
                var text = SourceText.From(await File.ReadAllTextAsync(path, cancellationToken));
                solution = solution.WithDocumentText(document.Id, text);
            }
            if (!_workspace!.TryApplyChanges(solution))
            {
                return false;
            }
            _solution = solution;
            return true;
        }
        catch (OperationCanceledException)
        {
            // Отмена во время инкрементального обновления — не «инкремент не удался»:
            // пробрасываем, чтобы не стартовать тяжёлую полную перезагрузку workspace.
            throw;
        }
        catch
        {
            return false;
        }
    }

    internal static Document? FindDocument(Solution solution, string filePath)
    {
        foreach (var project in solution.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not null &&
                    document.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase))
                {
                    return document;
                }
            }
        }
        return null;
    }

    // bin/obj живут внутри каталогов проектов; остальное отсекает сам список корней скана.
    private static readonly string[] SkippedDirectoryNames = { "run", "bin", "obj", ".git", ".vs" };

    /// <summary>
    /// Директории проектов самого солюшена — единственные, где живут его исходники.
    /// Универсально: изменение «чужого» .cs вне проектов не даёт ложной полной перезагрузки.
    /// </summary>
    private IEnumerable<string> ProjectDirectories()
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_solution is not null)
        {
            foreach (var project in _solution.Projects)
            {
                if (project.FilePath is not null)
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(project.FilePath));
                    if (dir is not null)
                    {
                        directories.Add(dir);
                    }
                }
            }
        }
        return directories;
    }

    private bool SourcesChangedSince(DateTime since)
    {
        if (_solution is null)
        {
            return true;
        }
        foreach (var dir in ProjectDirectories())
        {
            foreach (var file in EnumerateRecursive(dir, "*.cs"))
            {
                if (File.GetLastWriteTime(file) > since)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Принадлежит ли файл солюшену инстанса (ROSLYN.md «Скоуп: только домашний
    /// солюшен»): каталог файла под каталогом любого проекта солюшена. Состав
    /// проектов берётся с ДИСКА (.slnx/.sln/csproj) — без загрузки workspace
    /// (ленивая загрузка сохраняется) и всегда актуален (правка .slnx агентом
    /// видна сразу). AgentLoop по этому ответу решает, запускать ли диагностику:
    /// .cs во worktree внешнего проекта домашний солюшен не трогает — чужие
    /// ошибки солюшена к такой правке прилипать не должны.
    /// </summary>
    public bool ContainsSourceFile(string filePath)
    {
        try
        {
            var full = Path.GetFullPath(filePath);
            foreach (var dir in ProjectDirectoriesFromDisk())
            {
                if (IsUnderDirectory(full, dir))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            // Невалидный путь/сбой разбора — вне солюшена: диагностика не
            // запускается (принцип ROSLYN.md: проверка скоупа не роняет ход).
            return false;
        }
    }

    /// <summary>
    /// Каталоги проектов с диска: сам csproj (однопроектный инстанс) или
    /// проекты из .slnx/.sln (абсолютные пути). Пусто — файл солюшена не
    /// читается (считаем: вне солюшена).
    /// </summary>
    private IEnumerable<string> ProjectDirectoriesFromDisk()
    {
        if (Path.GetExtension(_projectFile).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(_projectFile);
            if (dir is not null)
            {
                yield return dir;
            }
            yield break;
        }
        foreach (var projectPath in ProjectPathsFromDisk(_projectFile) ?? [])
        {
            var dir = Path.GetDirectoryName(projectPath);
            if (dir is not null)
            {
                yield return dir;
            }
        }
    }

    /// <summary>Файл под каталогом (граница — разделитель, иначе «C:\foo» поймал бы «C:\foobar»).</summary>
    private static bool IsUnderDirectory(string filePath, string directory)
    {
        var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        var prefix = fullDir + Path.DirectorySeparatorChar;
        // Windows: регистронезависимо (пути из тулз и из солюшена могут разъезжаться регистром).
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return filePath.StartsWith(prefix, comparison);
    }

    /// <summary>Изменение структуры сборки (slnx/sln/csproj) требует полной перезагрузки.</summary>
    private bool ProjectsChangedSince(DateTime since)
    {
        if (!File.Exists(_projectFile))
        {
            return true;
        }
        if (File.GetLastWriteTime(_projectFile) > since)
        {
            // Внешний генератор мог перегенерировать .sln/.slnx: mtime меняется, а состав
            // проектов тот же — перезагрузка не нужна (сравнение по списку путей).
            var extension = Path.GetExtension(_projectFile).ToLowerInvariant();
            if (extension is ".sln" or ".slnx" && _solution is not null)
            {
                var hash = ComputeProjectSetHashFromDisk(_projectFile);
                if (hash is not null && hash == _projectSetHash)
                {
                    // состав не изменился — дальше проверяем csproj'ы проектов
                }
                else
                {
                    return true;
                }
            }
            else
            {
                return true;
            }
        }
        if (_solution is null)
        {
            return true;
        }
        foreach (var project in _solution.Projects)
        {
            var path = project.FilePath;
            if (path is not null && File.Exists(path) && File.GetLastWriteTime(path) > since)
            {
                return true;
            }
            // Directory.Build.props/targets в директории проекта (общие свойства сборки).
            var dir = Path.GetDirectoryName(Path.GetFullPath(path ?? string.Empty));
            if (dir is not null)
            {
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                {
                    var propsPath = Path.Combine(dir, name);
                    if (File.Exists(propsPath) && File.GetLastWriteTime(propsPath) > since)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private IEnumerable<string> EnumerateSourceFiles()
    {
        foreach (var dir in ProjectDirectories())
        {
            foreach (var file in EnumerateRecursive(dir, "*.cs"))
            {
                yield return file;
            }
        }
    }

    /// <summary>
    /// «Отпечаток» множества проектов: списком путей (из живого Solution или из текста
    /// солюшена на диске). Сравнение отпечатков вместо mtime — защита от перегенерации
    /// .sln: файл новый, а состав тот же.
    /// </summary>
    private static string? ComputeProjectSetHash(Solution solution)
    {
        var paths = solution.Projects
            .Select(p => p.FilePath)
            .Where(p => !string.IsNullOrEmpty(p))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        return string.Join(';', paths);
    }

    private static string? ComputeProjectSetHashFromDisk(string solutionFile)
    {
        var paths = ProjectPathsFromDisk(solutionFile);
        return paths is null ? null : string.Join(';', paths);
    }

    /// <summary>
    /// Абсолютные пути проектов из файла солюшена на диске (.slnx/.sln); null —
    /// файл не читается. Пути нормализуются через Path.GetFullPath: отпечаток
    /// сравнивается с <see cref="ComputeProjectSetHash"/> (абсолютные FilePath
    /// из живого Solution) в ОДНОЙ форме — иначе «состав тот же» никогда не
    /// срабатывало (относительные пути из файла ≠ абсолютные из Solution), и
    /// перегенерация .sln/.slnx всегда давала полную перезагрузку workspace.
    /// </summary>
    private static List<string>? ProjectPathsFromDisk(string solutionFile)
    {
        try
        {
            var text = File.ReadAllText(solutionFile);
            var dir = Path.GetDirectoryName(Path.GetFullPath(solutionFile))!;
            var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (solutionFile.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                // <Project Path="src/Foo/Foo.csproj" /> — значение Path="...".
                // IndexOf вместо regex: вербати-литерал с тремя кавычками — ловушка
                // при ручном экранировании.
                const string marker = "Path=\"";
                var start = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                while (start >= 0)
                {
                    start += marker.Length;
                    var end = text.IndexOf('"', start);
                    if (end < 0)
                    {
                        break;
                    }
                    paths.Add(Path.GetFullPath(Path.Combine(dir, text.Substring(start, end - start))));
                    start = text.IndexOf(marker, end, StringComparison.OrdinalIgnoreCase);
                }
            }
            else
            {
                // Project("...") = "Name", "path.csproj", "{GUID}" — путь к csproj
                // в кавычках; может содержать директории и обратные слэши
                // (src\Foo\Foo.csproj), поэтому захватываем весь кавычковый токен.
                foreach (Match match in Regex.Matches(text, @"""([^""]+\.csproj)"""))
                {
                    paths.Add(Path.GetFullPath(Path.Combine(dir, match.Groups[1].Value)));
                }
            }
            return paths.Count == 0 ? null : paths.ToList();
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> EnumerateRecursive(string directory, string pattern)
    {
        foreach (var file in Directory.EnumerateFiles(directory, pattern))
        {
            yield return file;
        }
        foreach (var sub in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(sub);
            if (!SkippedDirectoryNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var file in EnumerateRecursive(sub, pattern))
                {
                    yield return file;
                }
            }
        }
    }

    private static readonly object _locatorLock = new();

    private static void EnsureLocator()
    {
        if (_locatorRegistered)
        {
            return;
        }
        // Двойная проверка под локом: параллельные потребители (несколько агентов,
        // классы xUnit) не должны дёргать RegisterDefaults одновременно — гонка
        // check-then-act без лока.
        lock (_locatorLock)
        {
            if (!_locatorRegistered)
            {
                MSBuildLocator.RegisterDefaults();
                _locatorRegistered = true;
            }
        }
    }
}
