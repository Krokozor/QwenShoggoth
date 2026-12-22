namespace Shoggoth.Host;

/// <summary>
/// Пути конфиг-файлов и host-каталогов (инъекция в страницы UI: настройки,
/// диагностика). Конфиги — источник истины; UI читает/пишет их и горячо
/// применяет. <see cref="RepoRoot"/> — корень репозитория харнесса (дефолтный
/// старт пикера папки проекта, PROJECTS.md «Рабочая папка»).
/// </summary>
public sealed record ConfigPaths(
    string RepoRoot,
    string ConfigDirectory,
    string ProfilesDirectory,
    string ServersFile,
    string ReposFile,
    string ToolsFile,
    string DataDirectory,
    string BackgroundFile,
    string SettingsFile,
    string McpFile,
    string BrowserFile,
    string RoslynFile,
    string ServerPreferenceFile,
    string ServerStatesFile,
    string ToolbarFile);
