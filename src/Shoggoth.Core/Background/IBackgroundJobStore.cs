namespace Shoggoth.Core.Background;

/// <summary>
/// Персистентное хранилище фоновых джоб (data/background/, DESIGN.md §8).
/// Единственный писатель — рантайм (§8.1). Реализация — Infrastructure.
/// </summary>
public interface IBackgroundJobStore
{
    IReadOnlyList<BackgroundJob> Load();

    void Save(BackgroundJob job);

    void Delete(string jobId);
}