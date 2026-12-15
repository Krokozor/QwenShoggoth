namespace Shoggoth.Core.Storage;

/// <summary>
/// Имена каталогов состояния агента внутри data-root (wire-формат, DESIGN.md §8.2):
/// agents/&lt;id&gt;/…. Единый источник правды: FileAgentStore строит пути, Host
/// (песочница uploads в Api) и тулзы (OutputSearch — attachments) проверяют и
/// читают те же имена. Внутренние имена файлов (state.json, history.jsonl, …)
/// живут приватно в FileAgentStore — их никто снаружи не строит.
/// </summary>
public static class AgentFileNames
{
    public const string AgentsDir = "agents";
    public const string AttachmentsDir = "attachments";
    public const string UploadsDir = "uploads";
}