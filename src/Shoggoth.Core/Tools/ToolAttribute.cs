namespace Shoggoth.Core.Tools;

/// <summary>
/// Объявление тулзы (TOOL_EXPANSION волна R, порт QP [Tool]): имя и описание
/// для промпта. Параметры объявляются вложенным классом <c>Args</c> свойствами
/// с <see cref="ToolParameterAttribute"/> — <see cref="ToolSchema.From{TTool}"/>
/// строит из атрибутов <see cref="ToolDefinition"/> (схема — кодом, не ручная JSON-строка).
/// </summary>
/// <remarks>
/// Конвенция (DESIGN.md §22): описание тулзы и описания её параметров пишутся
/// НА АНГЛИЙСКОМ — большинство моделей лучше понимают tool-схемы на английском,
/// и на нём же меньше токенов. Образец формулировок — builtins QwenPlayground.
/// </remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ToolAttribute : Attribute
{
    public string Name { get; }

    public string Description { get; }

    /// <summary>
    /// Порядок в списке тулз запроса (порт QP [Tool(Order=N)]): кластеризует
    /// путаницы-тулзы рядом (локальный контраст при генерации имени; позиционного
    /// смещения у модели нет — частотой/«важностью» не используется).
    /// int.MaxValue — не задан («хвост»: тулза остаётся на своём месте в порядке
    /// регистрации, стабильная сортировка в <see cref="InMemoryToolRegistry.Definitions"/>).
    /// int? в параметрах атрибутов недопустим — отсюда сентинел (паттерн QP).
    /// </summary>
    public int Order { get; set; } = int.MaxValue;

    /// <summary>
    /// Группа (полка) тулзы (TOOL_SHELVES): по умолчанию Core — тулза рекламируется
    /// всегда. Сгруппированная тулза видна агенту только при активной полке.
    /// </summary>
    public ToolGroup Group { get; set; } = ToolGroup.Core;

    public ToolAttribute(string name, string description)
    {
        Name = name;
        Description = description;
    }
}
