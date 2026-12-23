namespace Shoggoth.Host;

/// <summary>
/// Песочная проверка путей вложений (ResolveAttachment в Program.cs).
/// Аудит 2026-12-23 (раунд 2) #5: drive-root («V:\») после GetFullPath
/// сохраняет трейлинг-сепаратор — снимаем его перед сборкой префикса, иначе
/// «V:\» + «\» дало бы «V:\\» и отклонило бы все относительные пути (тот же
/// дефект, что починен в AgentFileService.IsInsideRoot и ToolPaths.InsideRoot;
/// вынесен в отдельный класс, чтобы паттерн не разъезжался по копиям).
/// </summary>
public static class AttachmentSandbox
{
    /// <summary>Путь обязан лежать строго внутри корня (корень не считается).</summary>
    public static bool IsInsideRoot(string full, string root) =>
        full.StartsWith(
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}