using Microsoft.CodeAnalysis;

namespace Shoggoth.Core.Roslyn;

/// <summary>
/// Батчевая диагностика (ROSLYN.md волна 1): ошибки компиляции по всему домашнему
/// солюшену. Вызывается AgentLoop'ом после батча правок (не на каждую правку —
/// «знаем, что на конце, а не в середине»). Жёсткий таймаут (Task.Run + WaitAsync —
/// паттерн QP CollectRoslynErrors): висящий MSBuild-воркспейс не должен вешать ход;
/// по таймауту/ошибке диагностика пропускается (best-effort надстройка: отказ
/// диагностики ≠ отказ правки — урок QP, их EditDiagnostics ронял тулзу пробросом).
/// </summary>
public static class RoslynDiagnostics
{
    /// <summary>
    /// Собрать Error-диагностики по всем проектам солюшена. Null — чисто либо
    /// диагностика недоступна (таймаут/отказ); иначе строки «CSxxxx путь:строка:
    /// сообщение», склеенные переводом строк. Пути — относительно каталога солюшена
    /// (корня репозитория). Кап ошибок не нужен: размер приклеенного к результату
    /// тулзы берёт на себя AutoCap (ROSLYN.md «Решения владельца» п.5).
    /// </summary>
    public static async Task<string?> CollectErrorsAsync(
        RoslynService service, int timeoutSeconds, CancellationToken cancellationToken)
    {
        try
        {
            // Тело — синхронно внутри Task.Run: MSBuild-оценка может блокировать поток
            // без наблюдения токена, прерывание обеспечивает внешний WaitAsync (QP-паттерн).
            var task = Task.Run(() => CollectErrorsCore(service, cancellationToken), cancellationToken);
            var errors = await task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
            return errors.Count == 0 ? null : string.Join('\n', errors);
        }
        catch (TimeoutException)
        {
            // Жёсткий таймаут — пропускаем диагностику, батч завершается штатно.
            return null;
        }
        catch (OperationCanceledException)
        {
            // Отмена хода — пробрасываем (AgentLoop сам обрабатывает отмену).
            throw;
        }
        catch
        {
            // Любой иной сбой — диагностика недоступна, но правки стоят.
            return null;
        }
    }

    private static List<string> CollectErrorsCore(
        RoslynService service, CancellationToken cancellationToken)
    {
        var solution = service.GetSolutionAsync(cancellationToken).GetAwaiter().GetResult();
        // Солюшен харнесса лежит в корне репозитория — каталог .slnx и есть корень.
        var root = Path.GetDirectoryName(service.ProjectFile) ?? service.ProjectFile;
        var errors = new List<string>();
        foreach (var project in solution.Projects)
        {
            var compilation = project.GetCompilationAsync(cancellationToken).GetAwaiter().GetResult();
            if (compilation is null)
            {
                continue;
            }
            foreach (var diagnostic in compilation.GetDiagnostics(cancellationToken))
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }
                var position = diagnostic.Location.GetLineSpan();
                var path = position.Path is not null ? Relative(root, position.Path) : "?";
                errors.Add($"{diagnostic.Id} {path}:{position.StartLinePosition.Line + 1}: {diagnostic.GetMessage()}");
            }
        }
        return errors;
    }

    private static string Relative(string root, string path)
    {
        try
        {
            return Path.GetRelativePath(root, path);
        }
        catch
        {
            // Чужой корень (другой диск/UNC) — оставляем как есть.
            return path;
        }
    }
}
