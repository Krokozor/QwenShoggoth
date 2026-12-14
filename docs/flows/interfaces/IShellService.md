# IShellService · Tools

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/10) · QwenShoggoth `main`

Выполняет команду через выбранный интерпретатор или запускает отдельный процесс с журналом.

Объявление в `src/Shoggoth.Core/Tools/Shell/IShellService.cs:27-70`

## Контракт

```csharp
Task<ShellRunResult> RunAsync(string workDir, string command, ShellInterpreter interpreter, int timeoutSeconds, CancellationToken cancellationToken = default, Action<string>? onOutput = null, bool isBuild = false)
Task<(System.Diagnostics.Process Process, string LogPath)> StartDetachedAsync(string workDir, string command, ShellInterpreter interpreter, string logPath, CancellationToken cancellationToken = default)
Task<IReadOnlyList<ChildProcessInfo>> FindLiveChildrenAsync(int parentPid, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `ShellService` · `src/Shoggoth.Infrastructure/Shell/ShellService.cs:18`

## Связанные сценарии

- [От назначения задачи до слияния](../flows/git.md)
