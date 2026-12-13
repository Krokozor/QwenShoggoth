namespace Shoggoth.Core.SelfBuild;

/// <summary>Результат запуска процесса.</summary>
public sealed record ProcessResult(bool Success, int ExitCode, string Output, string Error);

/// <summary>
/// Запуск процессов (сборка, тест-гейт). Реализация — Infrastructure (Process +
/// ArgumentList: инъекция аргументов невозможна; timeout → kill дерева + partial
/// output, урок QP §16.6). Шов для тестов: фейк-раннер в юнит-тестах.
/// </summary>
public interface IProcessRunner
{
    /// <param name="onOutputLine">
    /// Живой стрим строк вывода (stdout+stderr) для наблюдателей (лаунчер:
    /// прогресс тест-гейта). Вызывается из потоков чтения пайпов — потребитель
    /// обязан быть потокобезопасным и не блокировать. Исключения наблюдателя
    /// чтение не ломают. null — стрим не нужен.
    /// </param>
    Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default,
        int timeoutSeconds = 600,
        Action<string>? onOutputLine = null);
}