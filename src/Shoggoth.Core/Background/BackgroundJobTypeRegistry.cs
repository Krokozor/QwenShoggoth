namespace Shoggoth.Core.Background;

/// <summary>
/// Реестр типов фоновых джоб (id → <see cref="IBackgroundJobType"/>). Регистрируется
/// в композиционном корне (Host); раннер ищет тип по <see cref="BackgroundJob.Type"/>.
/// </summary>
public sealed class BackgroundJobTypeRegistry
{
    private readonly Dictionary<string, IBackgroundJobType> _types = new(StringComparer.Ordinal);

    public void Register(IBackgroundJobType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        _types[type.Id] = type;
    }

    public IBackgroundJobType? Find(string typeId) =>
        _types.TryGetValue(typeId, out var type) ? type : null;

    public IReadOnlyCollection<IBackgroundJobType> All => _types.Values.ToList();
}