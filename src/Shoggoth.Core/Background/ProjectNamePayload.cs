namespace Shoggoth.Core.Background;

/// <summary>
/// Wire-контракт payload'а джобы «project-name» (PROJECTS.md «Именование»):
/// триггер авто-именования (<c>Projects/ProjectNameTrigger</c>) сериализует его
/// и ставит джобу в очередь, <see cref="ProjectNameJobType"/> её читает.
/// Формат переживает рестарты (джобы лежат в data/background/) — producer и
/// consumer делят один тип, чтобы контракт не разъезжался (образец —
/// <see cref="BeautifyPayload"/>). Сериализация — <c>DomainJson.Options</c>
/// (PascalCase-свойства, разбор case-insensitive).
/// </summary>
public sealed class ProjectNamePayload
{
    public string ProjectId { get; set; } = "";

    public string DirectorId { get; set; } = "";
}