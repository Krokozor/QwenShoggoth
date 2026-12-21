namespace Shoggoth.Host;

/// <summary>
/// Пути конфиг-файлов (инъекция в страницы UI: настройки, диагностика).
/// Конфиги — источник истины; UI читает/пишет их и горячо применяет.
/// </summary>
public sealed record ConfigPaths(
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
