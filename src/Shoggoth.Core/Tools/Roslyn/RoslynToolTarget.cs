using Shoggoth.Core.Roslyn;

namespace Shoggoth.Core.Tools.Roslyn;

/// <summary>
/// Roslyn-цель вызова тулзы (ROSLYN.md волна 3): per-agent трек (внешний
/// проект/worktree) либо домашний солюшен. Правила резолва — паттерн QP
/// CSharpProjects.Resolve:
/// 1. Явный per-agent трек (csharp.json в папке данных агента) выигрывает
///    ВСЕГДА — даже когда WorkDir внутри харнесса (осознанный выбор агента);
/// 2. Трека нет + WorkDir не задан или под корнем харнесса → домашний
///    солюшен (преднастройка — дефолт, когда никто ничего не выбирал);
/// 3. Трека нет + WorkDir где-то ещё → честная ошибка. Молчаливого fallback
///    на домашний НЕТ: худший исход — модель думает, что смотрит чужой проект,
///    а получает харнесс.
///
/// Резолвинг — на КАЖДЫЙ вызов (трек может поменяться в середине сессии —
/// roslyn_track/roslyn_untrack). Экземпляры тулз шарятся между параллельными
/// агентами: состояние в тулзах не копим, всё из контекста.
/// </summary>
public sealed class RoslynToolTarget
{
    private readonly RoslynService _home;
    private readonly string _homeRoot;

    public RoslynToolTarget(RoslynService home)
    {
        _home = home;
        _homeRoot = Path.GetDirectoryName(home.ProjectFile) ?? home.ProjectFile;
    }

    /// <summary>Домашний инстанс (солюшен харнесса) — для тулз без трека.</summary>
    public RoslynService Home => _home;

    /// <summary>Корень харнесса (директория домашнего солюшена).</summary>
    public string HomeRoot => _homeRoot;

    /// <summary>
    /// Общий пролог roslyn-тулз (DRY-аудит 2026-12-26 §2.2): строгий разбор
    /// аргументов + резолв цели вызова. Битые аргументы бросаются (реестр
    /// превратит в «Error: …» текст); резолв не удался → (null, null,
    /// error-текст) — тулз отдаёт его модели. Порядок как в прологе тулз:
    /// сначала разбор, потом резолв.
    /// </summary>
    public (TArgs Args, RoslynService? Service, string? Error) ResolveAndParse<TArgs>(
        string argumentsJson,
        ToolContext context)
        where TArgs : class, new()
    {
        using var document = ToolArguments.Parse(argumentsJson);
        var args = ToolBinding.Bind<TArgs>(document);
        var (service, resolveError) = Resolve(context);
        return service is null ? (default!, null, resolveError) : (args, service, null);
    }

    /// <summary>
    /// Разрешить цель для вызова: сервис + null, либо null + error-текст для
    /// модели (трек указывает на исчезнувший файл / нет трека вне харнесса).
    /// </summary>
    public (RoslynService? Service, string? Error) Resolve(ToolContext context)
    {
        // 1. Явный per-agent трек (csharp.json в папке данных агента).
        var trackPath = context.ResolveAgentPath?.Invoke(CSharpTrack.FileName);
        if (trackPath is not null)
        {
            var track = CSharpTrack.Load(trackPath);
            if (track is not null)
            {
                if (!File.Exists(track.ProjectFile))
                {
                    return (null,
                        $"Error: трекаемый C#-проект больше не существует: {track.ProjectFile}. " +
                        "Оттрекайте заново через roslyn_track.");
                }
                return (RoslynService.ForProjectFile(track.ProjectFile), null);
            }
        }

        // 2. Home-преднастройка: WorkDir не задан (тесты/прямой запуск) или под корнем харнесса.
        if (context.WorkDir is null || IsHomeRoot(context.WorkDir))
        {
            return (_home, null);
        }

        // 3. Честная ошибка — без fallback на дом.
        return (null,
            $"Error: для этого агента не трекается ни один C#-проект (рабочая папка '{context.WorkDir}'). " +
            "Укажите проект через roslyn_track: .slnx/.sln/.csproj-файл или папку с ровно одним из них.");
    }

    /// <summary>WorkDir — сам харнесс или его подпапка?</summary>
    public bool IsHomeRoot(string workDir)
    {
        var home = Path.GetFullPath(_homeRoot);
        var root = Path.GetFullPath(workDir);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        // Аудит 2026-12-23 (раунд 2) #5: drive-root («V:\») после GetFullPath
        // сохраняет трейлинг-сепаратор — снимаем его перед сборкой префикса
        // (тот же дефект, что починен в AgentFileService.IsInsideRoot).
        var prefix = home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return string.Equals(root, home, comparison)
            || root.StartsWith(prefix, comparison);
    }
}