namespace Shoggoth.Core.Scripts;

/// <summary>
/// Документация метода фасада домейн-API (SCRIPT_BUNDLES волна 1): единственный
/// источник для генерируемых доков <see cref="FacadeDocs"/> (discoverability:
/// источник истины — сам тип фасада, рукописных схем нет, урок ToolSchemaTests).
///
/// Guard-тест дрейфа: КАЖДЫЙ публичный метод фасада обязан нести этот атрибут —
/// иначе сгенерированные доки молча расходятся с фасадом (Render бросает громко).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ScriptApiDocAttribute : Attribute
{
    public ScriptApiDocAttribute(string summary) => Summary = summary;

    /// <summary>Однострочное описание для генерируемых доков (английский, конвенция §22).</summary>
    public string Summary { get; }
}