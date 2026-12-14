namespace Shoggoth.Core.Tools;

/// <summary>
/// Параметр тулзы (TOOL_EXPANSION волна R, порт QP [ToolParameter]): описание
/// для схемы, флаг обязательности и явное wire-имя (по умолчанию — snake_case
/// от имени свойства; <see cref="ToolSchema.ToSnakeCase"/> — единая функция
/// для схемы и биндера, чтобы имена не разъезжались).
/// Описание — на английском (конвенция DESIGN.md §22); значения из настроек —
/// плейсхолдерами {{tool_смысл}} (<see cref="ToolLimitTemplates"/>, DESIGN.md §22.5).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ToolParameterAttribute : Attribute
{
    public string? Name { get; set; }

    public string Description { get; set; }

    public bool Required { get; set; }

    public ToolParameterAttribute(string description = "")
    {
        Description = description;
    }
}