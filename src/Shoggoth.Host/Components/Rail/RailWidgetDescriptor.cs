using Microsoft.AspNetCore.Components;

namespace Shoggoth.Host.Components.Rail;

/// <summary>
/// Виджет правого релса (WORKSPACE_RAIL): единица контента с саммари для
/// свёрнутого вида. Id стабилен — на нём держатся порядок и open/close
/// (переименование Title состояние не ломает). Виджет о релсе не знает:
/// хедер, сворачивание и персистентность — за RailPanel/RailWidget.
/// </summary>
/// <param name="Id">Стабильный идентификатор (персистентное состояние и порядок).</param>
/// <param name="Title">Заголовок в хедере.</param>
/// <param name="Icon">Глиф/эмодзи иконки.</param>
/// <param name="Summary">Саммари свёрнутого вида — обязателен по контракту (свёрнуто ≠ спрятано).</param>
/// <param name="Content">Тело виджета; рендерится только когда виджет открыт (ленивый рендер).</param>
/// <param name="Actions">Опциональные кнопки хедера (рендерит релс, логика — виджета).</param>
/// <param name="DefaultOpen">open/close при первом запуске (нет персистентного состояния).</param>
/// <param name="Settings">
/// Опциональное меню настроек виджета (KANBAN_VISIBILITY волна 2): если задано,
/// релс рисует в хедере гаечный ключ 🔧; клик открывает/закрывает панель с этим
/// контентом над телом виджета. Состояние настроек (открыта ли панель, сами
/// параметры) — за виджетом/страницей; релс знает только «есть настройки / нет».
/// </param>
public sealed record RailWidgetDescriptor(
    string Id,
    string Title,
    string Icon,
    RenderFragment Summary,
    RenderFragment Content,
    RenderFragment? Actions = null,
    bool DefaultOpen = false,
    RenderFragment? Settings = null);
