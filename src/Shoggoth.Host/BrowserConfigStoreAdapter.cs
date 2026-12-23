using Shoggoth.Core.Browser;
using Shoggoth.Infrastructure.Config;

namespace Shoggoth.Host;

/// <summary>
/// Адаптер BrowserConfigStore для IBrowserConfigStore (T-5).
/// Обёртка над статическим BrowserConfigStore.Load/Save/Update.
/// </summary>
public sealed class BrowserConfigStoreAdapter(string configPath) : IBrowserConfigStore
{
    public BrowserConfig Load() => BrowserConfigStore.Load(configPath);

    public void Save(BrowserConfig config) => BrowserConfigStore.Save(configPath, config);

    public void Update(Action<BrowserConfig> mutate) => BrowserConfigStore.Update(configPath, mutate);
}