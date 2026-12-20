namespace Shoggoth.Core.Toolbar;

/// <summary>
/// Реестр дескрипторов виджетов хедеров (TOOLBAR_WIDGETS). Поверхности:
/// «workspace-node» — хедер ноды «Пространства» (волна 1); «agents-card» —
/// хедер карточки /agents (волна 2). Дефолты = текущее поведение до внедрения
/// редактора; персонализация (сторона/видимость/порядок) живёт в
/// <see cref="ToolbarConfig"/> и на дефолты не влияет, пока не тронута.
/// </summary>
public static class ToolbarWidgetRegistry
{
    public const string WorkspaceNode = "workspace-node";
    public const string AgentsCard = "agents-card";

    private static readonly Dictionary<string, ToolbarWidgetDescriptor[]> Descriptors = new(StringComparer.Ordinal)
    {
        // «стоп» в хедере нет: кнопка остановки хода переехала в композер ноды
        // (футер ws-node-footer, паритет с чатом агента [Отправить][▶][⏹]).
        [WorkspaceNode] =
        [
            new("attention", "Колокольчик оповещений", ToolbarSide.Left, true, 0),
            new("state", "Бейдж состояния", ToolbarSide.Left, true, 1),
            new("slot", "Чип серверного слота", ToolbarSide.Left, true, 2),
            new("browser", "Кнопка браузера", ToolbarSide.Right, true, 1),
            new("menu", "Меню «⋮»", ToolbarSide.Right, true, 2),
            new("collapse", "Свернуть/развернуть", ToolbarSide.Right, true, 3),
            new("openchat", "Полный чат", ToolbarSide.Right, true, 4),
            // Быстрые приоритеты: попап со SlotPriority + ServerPicker Ordered.
            // Выключен по дефолту — опция, а не шум в каждом хедере.
            new("priorities", "Приоритеты (быстрые)", ToolbarSide.Right, false, 5),
        ],
        [AgentsCard] =
        [
            new("state", "Бейдж состояния", ToolbarSide.Left, true, 0),
            new("error", "Бейдж ошибки", ToolbarSide.Left, true, 1),
            new("head-offline", "Бейдж «голова списка оффлайн»", ToolbarSide.Left, true, 2),
            new("task", "Бейдж задачи", ToolbarSide.Left, true, 3),
            new("shelves", "Бейдж полок", ToolbarSide.Left, true, 4),
            new("todo", "Бейдж TODO-плана", ToolbarSide.Left, true, 5),
            new("inbox", "Бейдж inbox", ToolbarSide.Left, true, 6),
            new("menu", "Меню «⋮»", ToolbarSide.Right, true, 0),
        ],
    };

    /// <summary>Дескрипторы поверхности (пусто — поверхность неизвестна).</summary>
    public static IReadOnlyList<ToolbarWidgetDescriptor> For(string surface) =>
        Descriptors.TryGetValue(surface, out var list) ? list : [];

    /// <summary>
    /// Эффективный список виджетов поверхности: дескриптор + переопределение из
    /// конфига (сторона/видимость/порядок), отсортированный по (сторона, порядок).
    /// </summary>
    public static IReadOnlyList<ResolvedWidget> Resolve(string surface, ToolbarConfig? config)
    {
        var resolved = new List<ResolvedWidget>();
        foreach (var descriptor in For(surface))
        {
            var entry = (config?.Widgets ?? [])
                .FirstOrDefault(w => w is not null
                    && string.Equals(w.Surface, surface, StringComparison.Ordinal)
                    && string.Equals(w.Id, descriptor.Id, StringComparison.Ordinal));

            resolved.Add(new ResolvedWidget(
                descriptor,
                entry?.Side ?? descriptor.DefaultSide,
                entry?.Visible ?? descriptor.DefaultVisible,
                entry?.Order ?? descriptor.DefaultOrder));
        }

        return resolved
            .OrderBy(w => w.Side)
            .ThenBy(w => w.Order)
            .ToList();
    }
}