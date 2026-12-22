using System.Reflection;
using System.Text;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Генерируемые доки домейн-API (SCRIPT_BUNDLES волна 1, discoverability):
/// единственный источник истины — сам тип фасада (рефлексия по публичной
/// поверхности + <see cref="ScriptApiDocAttribute"/>). Рукописных схем нет —
/// урок ToolSchemaTests: ручная JSON-строка однажды уже роняла КАЖДЫЙ ход.
///
/// Двухуровневая discoverability (план SCRIPT_BUNDLES): push — компактный индекс
/// в промпте (следующие волны), pull — этот генератор через тулзу describe_api.
/// Метод фасада без атрибута → Render бросает громко (деградация громкая,
/// прецедент UiThreadPolicy): доки не должны молча расходиться с фасадом.
/// </summary>
public static class FacadeDocs
{
    public const string AgentsDomain = "agents";

    /// <summary>Домейны, для которых есть генерируемые доки.</summary>
    public static IReadOnlyList<string> Domains => [AgentsDomain];

    public static string Render(string domain) => domain switch
    {
        AgentsDomain => RenderFacade(typeof(AgentsFacade), "agents/v1"),
        _ => throw new InvalidOperationException(
            $"неизвестный домейн '{domain}' (доступны: {string.Join(", ", Domains)})"),
    };

    /// <summary>
    /// Компактный вариант для push-контура (SCRIPT_BUNDLES волна 4): сигнатуры
    /// без описаний — для индекса в промпте (бюджет токенов); полные доки с
    /// описаниями — <see cref="Render"/> (pull-контур, describe_api).
    /// </summary>
    public static string RenderCompact(string domain) => domain switch
    {
        AgentsDomain => RenderFacadeCompact(typeof(AgentsFacade), "agents/v1"),
        _ => throw new InvalidOperationException(
            $"неизвестный домейн '{domain}' (доступны: {string.Join(", ", Domains)})"),
    };

    private static string RenderFacadeCompact(Type facadeType, string version)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"// {version}");
        foreach (var method in facadeType
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                     .OrderBy(method => method.Name, StringComparer.Ordinal))
        {
            _ = method.GetCustomAttribute<ScriptApiDocAttribute>()
                ?? throw new InvalidOperationException(
                    $"метод фасада {facadeType.Name}.{method.Name} без [ScriptApiDoc] — " +
                    "генерируемые доки расходятся с фасадом (guard-тест дрейфа).");
            var parameters = string.Join(
                ", ",
                method.GetParameters().Select(parameter => $"{Short(parameter.ParameterType)} {parameter.Name}"));
            builder.AppendLine($"{Short(method.ReturnType)} {method.Name}({parameters});");
        }

        return builder.ToString();
    }

    private static string RenderFacade(Type facadeType, string version)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"// {version}");
        builder.AppendLine($"// {facadeType.Name}: домейн-API харнесса; вызов — C#-скриптом (agents_api).");
        builder.AppendLine();

        foreach (var method in facadeType
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                     .OrderBy(method => method.Name, StringComparer.Ordinal))
        {
            var doc = method.GetCustomAttribute<ScriptApiDocAttribute>()
                        ?? throw new InvalidOperationException(
                            $"метод фасада {facadeType.Name}.{method.Name} без [ScriptApiDoc] — " +
                            "генерируемые доки расходятся с фасадом (guard-тест дрейфа).");
            var parameters = string.Join(
                ", ",
                method.GetParameters().Select(parameter => $"{Short(parameter.ParameterType)} {parameter.Name}"));
            builder.AppendLine(doc.Summary);
            builder.AppendLine($"{Short(method.ReturnType)} {method.Name}({parameters});");
            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>Короткое имя типа для доков: без неймспейса, дженерики одним аргументом.</summary>
    private static string Short(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var tick = type.Name.IndexOf('`');
        var name = tick > 0 ? type.Name[..tick] : type.Name;
        var arguments = string.Join(", ", type.GetGenericArguments().Select(Short));
        return $"{name}<{arguments}>";
    }
}