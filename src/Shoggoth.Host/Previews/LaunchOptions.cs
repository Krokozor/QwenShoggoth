using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shoggoth.Host.Previews;

public enum LaunchMode { Serial, SerialBuilds, Parallel }
public enum LaunchPhase { Queued, Starting, Ready, Stopping, Stopped, Failed }
public sealed record LaunchKey(string Project, string TaskId, string Agent);
public sealed record LaunchState(LaunchPhase Phase, string Detail, string? Url = null, bool Recovered = false)
{
    public bool Active => Phase is not (LaunchPhase.Stopped or LaunchPhase.Failed);
}

public sealed class LaunchRecipe
{
    public string Repo { get; init; } = "";
    public string[] Command { get; init; } = [];
    public bool Service { get; init; } = true;
    public int StartupSeconds { get; init; } = 180;
}

public sealed class LaunchOptions
{
    public LaunchMode Mode { get; init; } = LaunchMode.Serial;
    public int Parallelism { get; init; } = 2;
    public int PreferredPort { get; init; }
    public Dictionary<string, LaunchRecipe> Projects { get; init; } = [];

    public static LaunchOptions Load(string path, Action<string>? warning = null)
    {
        if (!File.Exists(path)) return new();
        try { return Read(path); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            warning?.Invoke($"Не удалось загрузить launch.json ({ex.GetType().Name}). Новые запуски отключены.");
            return new();
        }
    }

    private static LaunchOptions Read(string path)
    {
        var options = JsonSerializer.Deserialize<LaunchOptions>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter<LaunchMode>(allowIntegerValues: false) }
        }) ?? throw new InvalidDataException("Пустая конфигурация запуска");
        if (options.Parallelism is < 1 or > 32 || options.PreferredPort is < 0 or > 65535 ||
            options.Projects == null || options.Projects.Values.Any(recipe =>
                recipe?.Command is not { Length: > 0 } || string.IsNullOrWhiteSpace(recipe.Command[0]) || recipe.Command.Any(arg => arg == null) ||
                string.IsNullOrWhiteSpace(recipe.Repo) || recipe.StartupSeconds is < 1 or > 3600))
            throw new InvalidDataException("Проверьте параметры launch.json");
        return options;
    }
}
