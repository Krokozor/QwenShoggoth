# IPtyService · Tools

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/9) · QwenShoggoth `main`

Запускает процесс с псевдотерминалом и связывает операции с владельцем AgentId. Вызовы находятся в `src/Shoggoth.Core/Tools/Shell/PtyTools.cs`.

Объявление в `src/Shoggoth.Core/Tools/Shell/IPtyService.cs:15-58`

## Контракт

```csharp
Task<(int Pid, string LogPath)> StartAsync(string commandLine, string workingDir, string logPath, AgentId owner, CancellationToken cancellationToken = default)
void Send(int pid, AgentId owner, byte[] bytes)
string ReadNew(int pid, AgentId owner, int maxBytes)
bool IsRunning(int pid)
void CleanupDeadSessions()
```

## Прямые реализации

- `PtyService` · `src/Shoggoth.Infrastructure/Shell/PtyService.cs:24`

## Связанные сценарии

Отдельного сценария для этого контракта в срезе нет.
Общий контекст — [Генерация и выполнение инструментов](../flows/agent-loop.md).
