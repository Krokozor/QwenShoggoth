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
    /// Опорная ветка: от неё форкаются ветки задач (D-4, волна 4) и в неё
    /// мерджится результат (review flow).
    /// </summary>
    public string BaseBranch { get; init; } = "main";
}