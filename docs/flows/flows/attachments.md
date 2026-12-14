# От изображения до запроса модели · `attachments`

[Карта](../INDEX.md) · [Схема](../index.html#attachments) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/attachments.md) · [JSON 1](../graph/attachments-1.json) · [JSON 2](../graph/attachments-2.json)

Файл сохраняется до отправки сообщения. В очереди и истории остаются путь и метаданные. Клиент читает байты при подготовке запроса к модели с поддержкой изображений.

- **Владелец состояния** — FileAgentStore хранит файл в каталоге агента, а AgentChat управляет списком вложений до отправки.
- **Вход** — Blazor или HTTP принимает файл, после проверки типа и размера SaveUpload сохраняет байты и возвращает путь.
- **Выход** — OpenAiLlmClient формирует для модели часть image_url с данными Base64 либо текст с путём и размером файла.
- **Правило** — ChatAttachment хранит ссылку на файл, при выключенном AllowImages клиент пропускает чтение байтов.
- **Сбой или отмена** — Если файл отсутствует или чтение завершилось ошибкой, TryBuildDataUrl возвращает null и в запрос попадает текстовая заглушка.

**Интерфейсы**

- [IAgentStore](../interfaces/IAgentStore.md)
- [ILlmClient](../interfaces/ILlmClient.md)

**Рядом**

- [От сообщения до хода агента](agent-turn.md)
- [Генерация и выполнение инструментов](agent-loop.md)
- [От запроса агента до ответа модели](inference.md)

## Участники

- **A** Чат · `AgentChat.razor`
- **B** HTTP API · `Api`
- **C** Файлы агента · `FileAgentStore`
- **D** Входящие · `AgentInbox`
- **E** Клиент модели · `OpenAiLlmClient`
- **F** Чтение файла · `ResolveAttachment`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → C** · Вызов · Выбрать файл в чате\
`OnAttachmentSelected(InputFileChangeEventArgs) → Store.SaveUpload(agentId, file.Name, bytes)` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:1077-1115`

**02 · B → C** · Вызов · Или загрузить по HTTP\
`POST /api/agents/{id}/attachments · multipart → HTTP 201 { path, mime, size, name }` · `src/Shoggoth.Host/Api.cs:658-702`

**03 · C → C** · Запись · Записать байты под новым именем\
`FileAgentStore.SaveUpload(string agentId, string fileName, byte[] content) → string` · `src/Shoggoth.Infrastructure/Storage/FileAgentStore.cs:211-238`

**04 · B → C** · Вызов · Отдельно показать превью\
`GET /api/agents/{id}/data?path=… → ReadDataFile(path) → Results.Bytes` · `src/Shoggoth.Host/Api.cs:707-724`

**05 · A → D** · Вызов · Отправить из чата\
`Supervisor.Send(session.Agent.Id, draft, "human", attachments: pendingAttachments.Count > 0 ? [.. pendingAttachments] : null)` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:1223-1253`

**06 · B → D** · Вызов · Или передать ссылки через API\
`POST /api/agents/{id}/messages · AttachmentRef(Path, Mime, Size) → ChatAttachment` · `src/Shoggoth.Host/Api.cs:597-644`

**07 · D → D** · Запись · Сохранить ссылки в очереди\
`InboxMessage { DeliveryId, Attachments } → session.Inbox.Enqueue → PersistInbox` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:95-111`

**08 · D → E** · Запись · Передать ссылки через историю\
`ToUserChatMessage(AgentSession, InboxMessage) → ChatMessage { Role = User, From, Attachments }` · `src/Shoggoth.Core/Runtime/AgentInbox.cs:334-348`

**09 · E → E** · Вызов · Проверить поддержку изображений\
`BuildContentParts(ChatMessage message, bool allowImages) → JsonArray` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:372-403`

**10 · E → F** · Вызов · Если изображения разрешены\
`ResolveAttachment · Func<string, byte[]?>` · `src/Shoggoth.Host/Program.cs:185-223`

**11 · F → E** · Ответ · Встроить картинку или заглушку\
`TryBuildDataUrl(ChatAttachment) → string? · image_url.url или text` · `src/Shoggoth.Infrastructure/Llm/OpenAiLlmClient.cs:381-434`

## Связанные тесты

- Сохранённые байты доступны по относительному пути. `tests/Shoggoth.Core.Tests/FileAgentStoreTests.cs:246-262`
- Модель с поддержкой изображений получает image_url с данными файла. `tests/Shoggoth.Core.Tests/LlmClientTests.cs:226-263`
- Без поддержки изображений клиент не вызывает функцию чтения файла. `tests/Shoggoth.Core.Tests/LlmClientTests.cs:265-301`

## Методы C# в диапазонах шагов

- 02, 04, 06 · [Api.MapShoggothApi · 34-810](../catalog/methods-2.md#method-33)
- 03 · [FileAgentStore.SaveUpload · 211-239](../catalog/methods-3.md#method-50)
- 07 · [AgentInbox.Send · 73-149](../catalog/methods-1.md#method-3)
- 08 · [AgentInbox.ToUserChatMessage · 334-348](../catalog/methods-1.md#method-4)
- 09, 11 · [OpenAiLlmClient.BuildContentParts · 372-404](../catalog/methods-5.md#method-101)
- 11 · [OpenAiLlmClient.TryBuildDataUrl · 411-434](../catalog/methods-5.md#method-105)
