using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;

namespace Shoggoth.Host;

/// <summary>
/// Маршрутизация: два независимых выключателя «прямые» и «гейтвей»
/// (config/routing.json). Заменяют трёхпозиционный ServerRoute: комбинация
/// выключателей — это старый режим (вкл+выкл = Напрямую, выкл+вкл = Гейтвей,
/// вкл+вкл = Оба). При первом запуске мигрирует из поля Route в gateway.json.
/// </summary>
public sealed class RoutingConfig
{
    private sealed record Settings(bool Direct, bool Gateway);

    // Старый формат gateway.json: Route — число (0 Direct, 1 Gateway, 2 Both).
    private sealed record LegacySource(string Url, string ApiKey, int Route);

    private readonly SlotManager _slots;
    private readonly string _file;

    public bool DirectEnabled { get; private set; }
    public bool GatewayEnabled { get; private set; }
    public event Action? Changed;

    public RoutingConfig(SlotManager slots, string file, string? legacyGatewayFile = null)
    {
        _slots = slots;
        _file = file;
        var settings = Load(file, legacyGatewayFile);
        DirectEnabled = settings.Direct;
        GatewayEnabled = settings.Gateway;
        _slots.SetRouting(DirectEnabled, GatewayEnabled);
    }

    /// <summary>Переключает способы; хотя бы один обязан остаться включённым.</summary>
    public void Set(bool direct, bool gateway)
    {
        if (!direct && !gateway)
            throw new ArgumentException("Хотя бы один способ подключения должен быть включён.");
        if (direct == DirectEnabled && gateway == GatewayEnabled) return;
        DirectEnabled = direct;
        GatewayEnabled = gateway;
        _slots.SetRouting(direct, gateway);
        try
        {
            Save(new Settings(direct, gateway));
        }
        finally
        {
            // Событие — даже при сбое записи файла: состояние в памяти уже
            // переключено (SlotManager/GatewayDiscovery должны синхронизироваться),
            // а вызывающий (UI) сам решит, что сообщить юзеру про файл.
            Changed?.Invoke();
        }
    }

    private static Settings Load(string file, string? legacyGatewayFile)
    {
        if (File.Exists(file))
        {
            try
            {
                // DomainJson.Options (case-insensitive) — как у остальных конфигов:
                // routing.json правят и руками, «direct» вместо «Direct» не должно
                // молча уводить в дефолт.
                var stored = JsonSerializer.Deserialize<Settings>(
                    File.ReadAllText(file), DomainJson.Options);
                if (stored is not null && (stored.Direct || stored.Gateway)) return stored;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Битый файл — мигрируем/дефолт, старт хоста не роняем.
            }
        }

        if (legacyGatewayFile is not null && File.Exists(legacyGatewayFile))
        {
            try
            {
                var legacy = JsonSerializer.Deserialize<LegacySource>(
                    File.ReadAllText(legacyGatewayFile), DomainJson.Options);
                if (legacy is not null)
                {
                    var migrated = legacy.Route switch
                    {
                        0 => new Settings(true, false),
                        1 => new Settings(false, true),
                        _ => new Settings(true, true),
                    };
                    AtomicFile.WriteAllText(file, JsonSerializer.Serialize(migrated, DomainJson.Indented));
                    return migrated;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        var fallback = new Settings(true, false);
        try
        {
            AtomicFile.WriteAllText(file, JsonSerializer.Serialize(fallback, DomainJson.Indented));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Записать не удалось (права/диск) — состояние живёт в памяти,
            // старт хоста не роняем (тот же принцип, что у чтения выше).
            // Следующий Set() попробует запись снова.
        }

        return fallback;
    }

    private void Save(Settings settings) =>
        AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(settings, DomainJson.Indented));
}
