namespace Shoggoth.Core.Git;

/// <summary>
/// Репозиторий из config/repos.json (DESIGN.md §9.1, «где живёт код» — настраиваемо).
/// </summary>
public sealed class RepoConfig
{
    public required string Name { get; init; }

    /// <summary>Абсолютный путь к репозиторию.</summary>
    public required string Path { get; init; }

    /// <summary>
    /// Опорная ветка. В Phase 2 ветки задач создаются от HEAD; поле — под будущий
    /// мердж в base (review flow).
    /// </summary>
    public string BaseBranch { get; init; } = "main";
}