# IAgentStore · Storage

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/0) · QwenShoggoth `main`

Хранит состояние агента, историю, очередь, слои, список дел и вложения. При проверке порядка записи начните с DrainInbox.

Объявление в `src/Shoggoth.Core/Storage/IAgentStore.cs:111-192`

## Контракт

```csharp
bool IsClosed { get; }
AgentStateRecord? LoadState(string agentId)
IReadOnlyList<AgentStateRecord> LoadAllStates()
void SaveState(AgentStateRecord record)
IReadOnlyList<ChatMessage> LoadHistory(string agentId)
void SaveHistory(string agentId, IReadOnlyList<ChatMessage> messages)
void AppendHistory(string agentId, IReadOnlyList<ChatMessage> messages)
IReadOnlyList<InboxMessage> LoadInbox(string agentId)
void SaveInbox(string agentId, IReadOnlyList<InboxMessage> messages)
AgentLayers? LoadLayers(string agentId)
void SaveLayers(string agentId, AgentLayers layers)
TodoList? LoadTodo(string agentId)
void SaveTodo(string agentId, TodoList list)
void BackupHistory(string agentId)
string ResolveAgentPath(string agentId, string relativePath)
string SaveAttachment(string agentId, string content)
string SaveUpload(string agentId, string fileName, byte[] content)
byte[]? ReadDataFile(string dataRootRelativePath)
```

## Прямые реализации

- `FileAgentStore` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:17`

## Связанные сценарии

- [Запуск и смена проекта](../flows/project.md)
- [От сообщения до хода агента](../flows/agent-turn.md)
- [История и восстановление](../flows/state.md)
- [От изображения до запроса модели](../flows/attachments.md)
- [Поручение и возврат отчёта](../flows/delegation.md)
- [Повтор, отмена и завершение хода](../flows/retry-policy.md)
- [Вопрос директора и ответ человека](../flows/human.md)
- [От назначения задачи до слияния](../flows/git.md)
