using Shoggoth.Core.Git;
using Shoggoth.Core.Projects;
using Shoggoth.Infrastructure.Config;

namespace Shoggoth.Host;

/// <summary>
/// Регистрация папки как репозитория (config/repos.json — глобальный список,
/// общий для всех проектов). Используется при создании проекта: владелец
/// указывает существующую папку — она становится репозиторием проекта.
///
/// Диск (repos.json) — источник истины: план строится от загруженного списка
/// (удаления из настроек уважаются), затем горячее применение ко всем живым
/// контейнерам (GitWorkspace.AddRepo — «горячее обновление из UI»).
/// </summary>
public static class RepoRegistration
{
    /// <summary>
    /// План нового репозитория для папки. Папка уже зарегистрирована
    /// (совпадение пути) — null: у проектов список общий, репозиторий уже
    /// есть. Иначе — RepoConfig с уникальным именем из имени папки
    /// (занятое имя → суффикс «-2», «-3», …); пустое имя папки (корень
    /// диска) → «repo».
    /// </summary>
    public static RepoConfig? Plan(IReadOnlyList<RepoConfig> existing, string folderPath)
    {
        var full = Normalize(folderPath);
        if (existing.Any(r => PathComparer.Equals(Normalize(r.Path), full)))
        {
            return null;
        }

        var baseName = Path.GetFileName(full);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "repo";
        }

        var taken = new HashSet<string>(
            existing.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        var name = baseName;
        var n = 2;
        while (!taken.Add(name))
        {
            name = $"{baseName}-{n++}";
        }

        return new RepoConfig { Name = name, Path = full };
    }

    /// <summary>
    /// Зарегистрировать папку как репозиторий: загрузить repos.json → план →
    /// сохранить → горячо применить ко всем живым контейнерам (новый проект
    /// уже в реестре — его GitWorkspace тоже получает репозиторий).
    /// Папка уже зарегистрирована — null, ничего не меняем.
    /// </summary>
    public static RepoConfig? Register(
        string reposFile,
        ProjectRegistry projects,
        string folderPath,
        Action<string>? warning = null)
    {
        var repos = RepoConfigLoader.Load(reposFile, warning).ToList();
        var planned = Plan(repos, folderPath);
        if (planned is null)
        {
            return null;
        }

        repos.Add(planned);
        RepoConfigLoader.Save(reposFile, repos);

        foreach (var container in projects.Containers)
        {
            container.Git.AddRepo(planned);
        }

        return planned;
    }

    /// <summary>
    /// Сравнение путей учитывает регистр ОС: на Windows пути регистронезависимы
    /// (V:\Repo и v:\repo — одна папка), на Unix — значимы.
    /// </summary>
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static string Normalize(string path)
    {
        try
        {
            // GetFullPath на Windows СОХРАНЯЕТ хвостовой разделитель
            // («V:\code\x\» → «V:\code\x\»), а GetFileName на таком пути пуст —
            // папка с хвостовым «\» (частый paste из проводника) получила бы
            // имя «repo». Тримим хвостовой «\»; у корня диска .NET разделитель
            // НЕ отрезает («V:\» остаётся «V:\»), а GetFileName на нём пуст →
            // фолбэк «repo» срабатывает (тест Plan_DriveRoot_FallsBackToRepo).
            var full = Path.GetFullPath(path);
            var trimmed = Path.TrimEndingDirectorySeparator(full);
            return trimmed.Length > 0 ? trimmed : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Битый путь в конфиге — сравниваем как есть (не роняем регистрацию).
            return path;
        }
    }
}
