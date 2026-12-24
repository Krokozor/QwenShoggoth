using System.Diagnostics;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// roslyn_track — указать, с каким C#-проектом работают roslyn_*-тулзы АГЕНТА
/// (порт QP CSharpTrackTool). Явное указание вместо авто-дискавери: решение
/// принимает агент. Трек — свойство агента: csharp.json в папке его данных
/// (переживает рестарт), НЕЗАВИСИМ от WorkDir (смена рабочей папки трек не
/// сбрасывает). Явный трек выигрывает у home-преднастройки.
///
/// Принимает файл (*.slnx/*.sln/*.csproj) или папку: ровно один кандидат —
/// взят, несколько — перечислены (агент выбирает файл явно), ноль — ошибка.
///
/// Загрузка воркспейса — СИНХРОННО в самом треке: осознанное действие, ждём
/// осознанно. Fail-fast: битый файл проекта узнаётся сразу, трек НЕ
/// сохраняется (для .slnx/.sln — исключение; .csproj MSBuild трактует
/// мягко: фантомный проект с 0 документов — поведение наследуется от Roslyn).
/// </summary>
[Tool(ToolNames.RoslynTrack,
    "Point the C# tools at a project for THIS agent: track a .slnx/.sln/.csproj file (or a folder " +
    "containing exactly one of them). The track is stored in the agent's data (survives restarts) " +
    "and is independent of the working folder; an explicit track takes precedence over the harness " +
    "preset, so it works even when the working folder is the harness root. Use when you need the " +
    "roslyn_* tools on a project the preset does not cover (worktrees, external repos, any .NET). " +
    "The workspace is loaded synchronously, so a broken project file is reported here and the " +
    "track is not saved.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynTrackTool : ITool
{
    public sealed class Args
    {
        [ToolParameter("Path to a .slnx/.sln/.csproj file, or a folder containing exactly one of them (relative to the working folder or absolute)", Required = true)]
        public string Path { get; set; } = string.Empty;
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynTrackTool>();

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<Args>(document);

        // #123: снимок корня на старте вызова; сверяем после резолва пути —
        // корень уехал → не треекаем проект, разрешённый от устаревшего корня.
        var root = context.CaptureRoot();

        var trackPath = context.ResolveAgentPath?.Invoke(CSharpTrack.FileName);
        if (trackPath is null)
        {
            return "Error: нет контекста агента — трек некуда сохранить.";
        }

        var (file, error) = ResolveProjectFile(context, args.Path);
        if (file is null)
        {
            return error!;
        }

        var mismatch = context.RootMismatch(root);
        if (mismatch is not null)
        {
            return context.Fail(mismatch);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var service = RoslynService.ForProjectFile(file);
            var solution = await service.GetSolutionAsync(cancellationToken);
            var projects = solution.Projects.ToArray();

            // Сохраняем только после успешной загрузки (fail-fast): список
            // проектов — из тёплого воркспейса (свеже, чем парсинг файла).
            CSharpTrack.Save(trackPath, file, projects.Select(p => p.Name).ToArray());

            var names = string.Join(", ", projects.Select(p => p.Name));
            return $"Tracked {file} for this agent (saved to the agent data folder).\n" +
                   $"Loaded {projects.Length} project(s) in {stopwatch.Elapsed.TotalSeconds:F1}s: {names}.";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RoslynService.ForgetProjectFile(file);
            return $"Error: failed to load '{file}': {ex.Message}\n(the track was not saved)";
        }
    }

    /// <summary>
    /// Файл → проверить расширение; папка → кандидаты (slnx/sln/csproj в самой
    /// папке, не рекурсивно). Относительный путь — от WorkDir агента; запечат
    /// нет: трекить можно проект ВНЕ рабочей папки (в этом смысл волны 3).
    /// internal — тестируется без загрузки воркспейса.
    /// </summary>
    internal static (string? File, string? Error) ResolveProjectFile(ToolContext context, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, "Error: обязателен параметр 'path'");
        }

        // System.IO.* явно: Path/File/Directory без префикса резолвятся в свойства тула.
        var full = System.IO.Path.IsPathRooted(path)
            ? path
            : context.WorkDir is null
                ? null
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(context.WorkDir, path));
        if (full is null)
        {
            return (null, "Error: у агента нет рабочей директории — укажите абсолютный путь");
        }

        if (System.IO.File.Exists(full))
        {
            var extension = System.IO.Path.GetExtension(full).ToLowerInvariant();
            return extension is ".slnx" or ".sln" or ".csproj"
                ? (full, null)
                : (null, $"Error: '{full}' is not a .slnx/.sln/.csproj file.");
        }
        if (System.IO.Directory.Exists(full))
        {
            var candidates = new List<string>();
            foreach (var name in System.IO.Directory.EnumerateFiles(full))
            {
                var extension = System.IO.Path.GetExtension(name).ToLowerInvariant();
                if (extension is ".slnx" or ".sln" or ".csproj")
                {
                    candidates.Add(name);
                }
            }
            if (candidates.Count == 1)
            {
                return (System.IO.Path.Combine(full, candidates[0]), null);
            }
            if (candidates.Count == 0)
            {
                return (null, $"Error: no .slnx/.sln/.csproj found in folder '{full}'.");
            }
            return (null, "Error: multiple C# project files in '" + full + "' — pass one explicitly:\n" +
                          string.Join("\n", candidates.Select(c => "  " + c)));
        }
        return (null, $"Error: path not found: {full}");
    }
}

/// <summary>
/// roslyn_untrack — снять трек проекта АГЕНТА (сброс к home-преднастройке/
/// честной ошибке) и освободить его Roslyn-воркспейс (после завершения
/// вполёте-вызовов). Порт QP CSharpUntrackTool.
/// </summary>
[Tool(ToolNames.RoslynUntrack,
    "Stop tracking the C# project of this agent (resets to the default: the harness solution " +
    "when the working folder is the harness root) and release its Roslyn workspace (frees " +
    "hundreds of MB). Use when done working on an external C# project. The working folder " +
    "itself is not changed.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynUntrackTool : ITool
{
    public sealed class Args
    {
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynUntrackTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        var trackPath = context.ResolveAgentPath?.Invoke(CSharpTrack.FileName);
        if (trackPath is null)
        {
            return Task.FromResult("Error: нет контекста агента — нечего оттрекать.");
        }

        var track = CSharpTrack.Load(trackPath);
        if (track is null)
        {
            return Task.FromResult("No C# project is tracked for this agent — nothing to untrack.");
        }
        CSharpTrack.Clear(trackPath);
        // Дождётся вполёте-вызовов (гейт инстанса), затем Dispose.
        RoslynService.ForgetProjectFile(track.ProjectFile);
        return Task.FromResult(
            $"Untracked {track.ProjectFile} for this agent; its Roslyn workspace was released.");
    }
}

/// <summary>
/// roslyn_projects — список проектов текущего трека АГЕНТА (порт QP
/// CSharpProjectsTool). Источник — csharp.json агента + дешёвый живой парсинг
/// самого файла солюшена (текст, без загрузки воркспейса — холодная загрузка
/// ради списка запрещена).
/// </summary>
[Tool(ToolNames.RoslynProjects,
    "List the projects of the C# project currently tracked for this agent (read from the " +
    "agent's csharp.json plus a cheap text parse of the solution file — no workspace load). " +
    "Use to see what the roslyn_* tools can see before loading the workspace.",
    Group = ToolGroup.Roslyn)]
public sealed class RoslynProjectsTool : ITool
{
    private readonly RoslynToolTarget _target;

    public RoslynProjectsTool(RoslynToolTarget target) => _target = target;

    public sealed class Args
    {
    }

    public ToolDefinition Definition { get; } = ToolSchema.From<RoslynProjectsTool>();

    public Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        var trackPath = context.ResolveAgentPath?.Invoke(CSharpTrack.FileName);
        var track = trackPath is null ? null : CSharpTrack.Load(trackPath);
        if (track is null)
        {
            var home = context.WorkDir is null || _target.IsHomeRoot(context.WorkDir);
            return Task.FromResult(home
                ? "No explicit track for this agent — the C# tools operate on the harness " +
                  "solution (home preset). Use roslyn_track to point them at another project."
                : "No C# project is tracked for this agent. Use roslyn_track to point the " +
                  "C# tools at a .slnx/.sln/.csproj file (or a folder containing exactly one " +
                  "of them).");
        }

        // Живой парсинг файла (дешёвый, текст) — свежее сохранённого списка;
        // fallback — список из csharp.json (заполняется на roslyn_track из
        // тёплого воркспейса).
        var fresh = CSharpTrack.ParseProjects(track.ProjectFile);
        var names = fresh.Length > 0 ? fresh : track.Projects;

        return Task.FromResult(
            $"Tracked for this agent: {track.ProjectFile}\n" +
            $"Projects ({names.Length}): {string.Join(", ", names)}");
    }
}