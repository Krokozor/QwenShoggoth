namespace Shoggoth.Core.Tools;

/// <summary>
/// Объявление тулзы (TOOL_EXPANSION волна R, порт QP [Tool]): имя и описание
/// для промпта. Параметры объявляются вложенным классом <c>Args</c> свойствами
/// с <see cref="ToolParameterAttribute"/> — <see cref="ToolSchema.From{TTool}"/>
/// строит из атрибутов <c>ToolDefinition</c> (схема — кодом, не ручная JSON-строка).
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ToolAttribute : Attribute
{
    public string Name { get; }

    public string Description { get; }

    public ToolAttribute(string name, string description)
    {
        Name = name;
        Description = description;
    }
}