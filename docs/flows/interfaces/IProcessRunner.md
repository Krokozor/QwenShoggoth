# IProcessRunner · SelfBuild

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/7) · QwenShoggoth `main`

Запускает процесс с аргументами, рабочей папкой и таймаутом. В самосборке используется для команд сборки и проверки.

Объявление в `src/Shoggoth.Core/SelfBuild/IProcessRunner.cs:11-26`

## Контракт

```csharp
Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null, CancellationToken cancellationToken = default, int timeoutSeconds = 600, Action<string>? onOutputLine = null)
```

## Прямые реализации

- `ProcessRunner` · `src/Shoggoth.Infrastructure/SelfBuild/ProcessRunner.cs:18`

## Связанные сценарии

- [Самосборка и смена версии хоста](../flows/build.md)
