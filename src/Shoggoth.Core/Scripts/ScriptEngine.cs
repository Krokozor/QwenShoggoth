using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Scripts;

/// <summary>
/// Результат исполнения скрипта (SCRIPT_BUNDLES, контракт возврата V2): текст +
/// картинки + статус. Ошибки — как данные (Ok=false, текст «Error: …»), не как
/// исключения наружу (прецедент ToolRegistry, §16.6); отмена пробрасывается.
/// </summary>
public sealed record ScriptResult(bool Ok, string Text, IReadOnlyList<string> ImagePaths)
{
    public static ScriptResult Fail(string error) => new(false, $"Error: {error}", []);
}

/// <summary>Инжекция в скрипт: объявленный тип + имя поля + значение (фасад, output).</summary>
public sealed record ScriptInject(Type DeclaredType, string Name, object Value);

/// <summary>
/// Результат компиляции (SCRIPT_BUNDLES волна 2): сборка + диагностика. Тип
/// резолвит потребитель: движок ищет свой __Script, генерация тулз — единственный
/// публичный IScriptTool.
/// </summary>
public sealed record CompileResult(bool Ok, Assembly? Assembly, string Diagnostics)
{
    public static CompileResult Fail(string diagnostics) => new(false, null, diagnostics);
}

/// <summary>Исходник для компиляции: путь (имя файла в диагностике) + содержимое.</summary>
public sealed record ScriptSource(string Path, string Content);

/// <summary>
/// Выход скрипта: запрос картинок в контекст модели (перцептивное действие,
/// паттерн Sandbox3D «каждое действие возвращает наблюдение»). Стейджинг байтов —
/// на стороне тулзы через <see cref="ToolContext.StageImage"/> (мультимодальность,
/// картинки только в user-роли); output лишь валидирует и собирает пути.
/// </summary>
public sealed class ScriptOutput
{
    private readonly List<string> _images = [];

    /// <summary>Запросить картинку в контекст модели (png/jpeg/gif/webp, файл существует).</summary>
    public void Image(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Image: путь обязателен");
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp"))
        {
            throw new InvalidOperationException(
                $"Image: неподдерживаемое расширение '{extension}' (png/jpeg/gif/webp)");
        }

        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Image: файл не найден: {path}");
        }

        _images.Add(path);
    }

    internal IReadOnlyList<string> Images => _images;
}

/// <summary>
/// In-process движок C#-скриптов (SCRIPT_BUNDLES волна 1, порт CSharpEngine из QP
/// sandbox3d): Roslyn-компиляция против текущего API харнесса (reference — сборка
/// Core + trusted runtime), обёртка скрипта в метод Execute, исполнение с
/// инжекциями. Compile-диагностики — первый контур фидбека (агент правит код без
/// исполнения); runtime-исключения — «Error: …» текст.
///
/// Ограничение волны 1: Assembly.Load в дефолтный ALC (hot-unload через collectible
/// AssemblyLoadContext — волна 3, формат бандла).
/// </summary>
public sealed class ScriptEngine
{
    private const string ScriptNamespace = "ShoggothScript";
    private const string ScriptTypeName = "__Script";

    private static readonly Lazy<MetadataReference[]> s_runtimeReferences = new(() =>
    {
        // Полный trusted platform partition (shared framework + сборки приложения):
        // type-forwarding (object/IReadOnlyList из System.Private.CoreLib →
        // System.Runtime) требует reference-сборки фасадов, без них CS0012.
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        var paths = (tpa ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Сборка Core может отсутствовать в TPA (прямой запуск/тесты) — добавляем явно.
        var core = typeof(AgentsFacade).Assembly.Location;
        if (!string.IsNullOrEmpty(core)
            && !paths.Any(path => string.Equals(path, core, StringComparison.OrdinalIgnoreCase)))
        {
            paths.Add(core);
        }

        return [.. paths.Select(path => MetadataReference.CreateFromFile(path))];
    });

    /// <summary>
    /// Компиляция исходника как есть (волна 2: генерация тулз). Using-преамбула
    /// предвключена — потребитель пишет только классы.
    /// </summary>
    public CompileResult Compile(string source) =>
        Compile([new ScriptSource("script.cs", source)], context: null);

    /// <summary>
    /// Компиляция набора исходников одним compilation'ом (волна 3: бандлы —
    /// несколько файлов, диагностика с путями файлов). <paramref name="context"/> —
    /// collectible AssemblyLoadContext бандла: сборка грузится в него и выгружается
    /// вместе с ним (дефолтный ALC не выгружается никогда).
    /// </summary>
    public CompileResult Compile(IReadOnlyList<ScriptSource> sources, AssemblyLoadContext? context)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = sources
            .Select(source => CSharpSyntaxTree.ParseText(source.Content, parseOptions, path: source.Path))
            .ToList();

        var parseErrors = trees
            .SelectMany(tree => tree.GetDiagnostics())
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
        if (parseErrors.Count > 0)
        {
            return CompileResult.Fail("compile:\n" + JoinDiagnostics(parseErrors));
        }

        var compilation = CSharpCompilation.Create(
            "ShoggothScript_" + Guid.NewGuid().ToString("N")[..8],
            trees,
            s_runtimeReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            return CompileResult.Fail("compile:\n" + JoinDiagnostics(emit.Diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        }

        stream.Position = 0;
        try
        {
            var assembly = context is null
                ? Assembly.Load(stream.ToArray())
                : context.LoadFromStream(stream)
                  ?? throw new InvalidOperationException("ALC не загрузил сборку");
            return new CompileResult(true, assembly, string.Empty);
        }
        catch (Exception ex)
        {
            return CompileResult.Fail($"load: {ex.Message}");
        }
    }

    public async Task<ScriptResult> RunAsync(
        string code,
        IReadOnlyList<ScriptInject> injects,
        ToolContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return ScriptResult.Fail("скрипт пуст");
        }

        var compiled = Compile(Wrap(code, injects));
        if (!compiled.Ok)
        {
            return ScriptResult.Fail(compiled.Diagnostics);
        }

        var type = compiled.Assembly!.GetType($"{ScriptNamespace}.{ScriptTypeName}");
        if (type is null)
        {
            return ScriptResult.Fail("внутренняя ошибка: тип скрипта не найден");
        }

        var instance = Activator.CreateInstance(type);
        if (instance is null)
        {
            return ScriptResult.Fail("внутренняя ошибка: не удалось создать экземпляр скрипта");
        }

        foreach (var inject in injects)
        {
            type.GetField(inject.Name)?.SetValue(instance, inject.Value);
        }

        var output = new ScriptOutput();
        // nameof(константы) вернул бы имя символа ("OutputFieldName"), а поле
        // в сгенерированном типе называется значением константы ("Out").
        type.GetField(OutputFieldName)?.SetValue(instance, output);

        object? value;
        try
        {
            var returned = type.GetMethod("Execute")!.Invoke(instance, null);
            if (returned is Task task)
            {
                await task.ConfigureAwait(false);
                value = task is Task<object> typed ? typed.Result : null;
            }
            else
            {
                value = returned;
            }
        }
        catch (OperationCanceledException)
        {
            throw; // отмена — наверх (прецедент ToolRegistry, §16.6)
        }
        catch (TargetInvocationException ex)
        {
            return ScriptResult.Fail(ex.InnerException?.Message ?? ex.Message);
        }
        catch (Exception ex)
        {
            return ScriptResult.Fail(ex.Message);
        }

        return new ScriptResult(true, Format(value), output.Images);
    }

    private const string OutputFieldName = "Out";

    /// <summary>
    /// Using-преамбула скриптов и генерируемых тулз (единый источник: скрипт и
    /// тулза видят одни и те же неймспейсы харнесса).
    /// </summary>
    public const string UsingsPrelude =
        "using Shoggoth.Core.Scripts;\n" +
        "using Shoggoth.Core.Agents;\n" +
        "using Shoggoth.Core.Llm;\n" +
        "using Shoggoth.Core.Tools;\n" +
        "using System;\n" +
        "using System.Linq;\n" +
        "using System.Collections.Generic;\n" +
        "using System.Threading;\n" +
        "using System.Threading.Tasks;\n";

    /// <summary>
    /// Обёртка скрипта в метод Execute (паттерн QP sandbox3d: скрипт — тело метода,
    /// инжекты — публичные поля). using-директивы предвключены — скрипт пишет тело.
    /// </summary>
    private static string Wrap(string code, IReadOnlyList<ScriptInject> injects)
    {
        var builder = new StringBuilder();
        builder.Append(UsingsPrelude);
        builder.AppendLine($"namespace {ScriptNamespace}");
        builder.AppendLine("{");
        builder.AppendLine($"    public class {ScriptTypeName}");
        builder.AppendLine("    {");
        foreach (var inject in injects)
        {
            builder.AppendLine($"        public {inject.DeclaredType.FullName} {inject.Name};");
        }

        builder.AppendLine($"        public ScriptOutput {OutputFieldName};");
        builder.AppendLine("        public async Task<object> Execute()");
        builder.AppendLine("        {");
        foreach (var line in code.Split('\n'))
        {
            builder.Append("            ").AppendLine(line.TrimEnd('\r'));
        }

        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("}");
        return builder.ToString();
    }

    private static string JoinDiagnostics(IEnumerable<Diagnostic> diagnostics) =>
        string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()));

    /// <summary>Формат возврата скрипта: строка как есть; список — построчно; прочее — ToString.</summary>
    private static string Format(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        System.Collections.IEnumerable enumerable =>
            string.Join("\n", enumerable.Cast<object?>().Select(Format)),
        _ => value.ToString() ?? string.Empty,
    };
}