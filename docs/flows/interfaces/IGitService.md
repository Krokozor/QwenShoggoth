# IGitService · Git

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/5) · QwenShoggoth `main`

Выполняет команды Git в указанной рабочей копии. Проверяйте результат операции перед изменением состояния карточки.

Объявление в `src/Shoggoth.Core/Git/IGitService.cs:14-52`

## Контракт

```csharp
Task<GitResult> RunAsync(string workDir, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default, int timeoutSeconds = 60)
Task<GitResult> StatusAsync(string workDir, CancellationToken cancellationToken = default)
Task<GitResult> DiffAsync(string workDir, string? target = null, CancellationToken cancellationToken = default)
Task<GitResult> LogAsync(string workDir, int count = 10, CancellationToken cancellationToken = default)
Task<GitResult> CommitAsync(string workDir, string message, IReadOnlyList<string>? paths = null, CancellationToken cancellationToken = default)
Task<GitResult> BranchAsync(string workDir, string name, CancellationToken cancellationToken = default)
Task<GitResult> MergeAsync(string workDir, string branch, CancellationToken cancellationToken = default)
Task<GitResult> WorktreeAddAsync(string repoPath, string worktreePath, string branch, CancellationToken cancellationToken = default)
Task<GitResult> WorktreeRemoveAsync(string repoPath, string worktreePath, CancellationToken cancellationToken = default)
Task<bool> BranchExistsAsync(string repoPath, string branch, CancellationToken cancellationToken = default)
```

## Прямые реализации

- `GitService` · `src/Shoggoth.Infrastructure/Git/GitService.cs:15`

## Связанные сценарии

- [Поручение и возврат отчёта](../flows/delegation.md)
- [От назначения задачи до слияния](../flows/git.md)
