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
    public const string AgentsHistoryDomain = "agents.history";

    /// <summary>Домейны, для которых есть генерируемые доки.</summary>
    public static IReadOnlyList<string> Domains => [AgentsDomain, AgentsHistoryDomain];

    public static string Render(string domain) => domain switch
    {
        AgentsDomain => RenderFacade(typeof(AgentsFacade), "agents/v1"),
        AgentsHistoryDomain => HistoryExamples,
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
        AgentsHistoryDomain => HistoryExamples, // примеры уже компактные
        _ => throw new InvalidOperationException(
            $"неизвестный домейн '{domain}' (доступны: {string.Join(", ", Domains)})"),
    };

    /// <summary>
    /// Hints для верификации действий воркеров через историю (волна 5).
    /// Директор вызывает describe_api(domain='agents.history') чтобы узнать
    /// что можно проверять через agents.History().
    /// </summary>
    private static string HistoryExamples => """
        // agents.history — верификация действий воркеров через историю разговора.
        //
        // Получить историю агента:
        //   var agent = agents.Get("W1");
        //   var history = agent.History();
        //
        // Все сообщения с аргументами (что воркер передал в тулзы):
        //   history.Messages
        //     .Where(m => m.Tool == "shell")
        //     .Select(m => new { m.Arguments, m.Content, m.Timestamp })
        //
        // Поиск по содержимому (grep по истории):
        //   history.Search("exit code: 7")
        //   history.Messages.Where(m => m.Content.Contains("error"))
        //
        // Статистика по инструментам:
        //   history.Statistics()  // "messages=42 toolResults=15\nshell=8, read_file=5, ..."
        //
        // Поиск лупов (одинаковые arguments подряд):
        //   var shellCalls = history.Messages.Where(m => m.Tool == "shell").ToList();
        //   var loops = shellCalls.GroupBy(m => m.Arguments).Where(g => g.Count() > 3);
        //
        // Проверка последнего результата:
        //   var last = history.Messages.LastOrDefault(m => m.Role == "Tool");
        //   last?.Content  // полный текст результата
        //
        // Поля AgentMessage:
        //   Id, Role, Content, Tool, Arguments, Outcome, Timestamp,
        //   DurationMs, PromptTokens, CompletionTokens
        //
        // ВАЖНО: история — это снапшот. LINQ по Messages безопасен.
        // Лимита нет: история очищается при компакции, query сам фильтрует.
        //
        // AgentRef (agents.Get / agents.ListAgents) — live-обёртка над агентом:
        //   Id, Name, Role, State, Persistent, IsRunning, Info()
        //   History()           — снапшот истории (см. выше)
        //   Todos()             — todo-лист воркера (строки)
        //   SetTodo([...])      — полная замена todo-листа
        //   Send("text")        — сообщение в inbox (пробуждает агента)
        //   Kill()              — убить агента (locked защищены)
        //   Spawn(spec)         — спавн подчинённого (родитель — этот агент)
        //   Boss / Subordinates — дерево агентов (Boss=null если начальник мёртв)
        """;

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