# MULTIMODAL — мультимодальность и аттачменты: картинки в чате и контексте

> Статус: **волна 1 реализована** (2026-12-10); волны 0/2/3/4 — запланировано.
> Решения обсуждения с владельцем:
> - скоуп — **только картинки**. Прочие файлы — потом; возможно чисто
>   текстовые, чтобы попадали в контекст как текст (шов под это зарезервирован:
>   MIME-диспетч в BuildMessage, волна 1);
> - стэк — **никакого llama.cpp**: кастомные современные OpenAI-совместимые
>   движки. Движки владельца имеют зрение и **не лимитируют число картинок**
>   на промпт (можно тысячи) — искусственных капов на количество не вводим;
> - wire-формат — OpenAI content parts + `image_url` c data URL; **строковый
>   content, когда картинок нет** (обратная совместимость с серверами,
>   чокящимися на массивы);
> - картинки **только в user-сообщениях** (assistant/tool с массивом контента —
>   неформат, серверы отклоняют);
> - `ServerEndpoint.Vision` — флаг способности; консервативный дефолт
>   (нет флага → не шлём картинки, деградируем в текстовую заглушку, запрос
>   НЕ роняем);
> - base64 в history.jsonl — **нет** (×1.37 к бинарю, нечитаемый журнал):
>   на диске файл, в истории ссылка;
> - мультимодальность — отдельный проход от TOOL_VISIBILITY (там волна 2 —
>   UI-задел: bytes-хранение, кликабельные attachment'ы, рендер картинок).
>   Этот план надстраивается поверх; пересечения помечены в волне 0.

## Ход реализации

**Волна 1 (ядро) — ГОТОВА (2026-12-10).** Проверки: `dotnet build` 0 errors;
`dotnet test` Core 552/552, Host 114/114 зелёные. Что сделано:

- `Core/Chat/ChatAttachment.cs` — новый тип (Path data-root-относительный,
  Mime, SizeBytes, Caption).
- `ChatMessage.Attachments` (`List<ChatAttachment>?`, null = старая история).
- `InboxMessage.Attachments` (init-свойство, null = старый inbox.jsonl).
- `ServerEndpoint.Vision` (bool, дефолт false — консервативно).
- `LlmRequest.AllowImages` + `AgentLoopRequest.AllowImages` — прокидка из
  endpoint'а через `AgentSupervisor.ResolveLlm` (четвёртый элемент кортежа)
  в цикл; `AgentLoop` кладёт в запрос.
- `OpenAiLlmClient`: конструктор += `Func<string, byte[]?>? attachmentResolver`;
  `BuildMessage`/`BuildPayload` стали instance-методами; при вложениях
  `content` — массив parts (text + image_url c data URL), без вложений —
  строка (байт-в-байт старый формат). Деградация (нет зрения / нет resolver'а /
  файл пропал) → текстовая заглушка `[изображение недоступно: …]`, запрос не
  падает; без зрения файл даже не открывается.
- `PromptSnapshot`: рендер `[image: path]` на вложение (честность снапшота).
- `Program.cs`: resolver байтов (песочница data-каталога, traversal отсечён)
  провязан в фабрику клиентов.
- Тесты: `LlmClientTests` (6: строка-регрессия, data URL, деградация ×3,
  пустой контент), `DomainModelSerializationTests` (round-trip attachments,
  старый history/inbox → null), `PromptSnapshotTests` ([image: path]).

**Волна 2 (человек → агент: загрузка + UI) — ГОТОВА (2026-12-10).**
Проверки: build 0 errors; Core 558/558, Host 114/114. Что сделано:

- `MultimodalOptions` (Core/Chat): `MaxUploadBytes` (10 МБ),
  `AllowedMimeTypes` (png/jpeg/gif/webp), `ImageTokenEstimate` (1024),
  `Sanitize`. Зарегистрирован синглтоном в DI (config-файл — полировка,
  бэклог).
- `IAgentStore.SaveUpload` + `FileAgentStore`: байты в `agents/<id>/uploads/`,
  возврат data-root-относительного пути; `SanitizeUploadName` (traversal-гард).
- `IAgentStore.ReadDataFile` + `FileAgentStore`: чтение байтов под data-root
  (песочница `JsonFileStore.Resolve`).
- `Api.cs`: `POST /api/agents/{id}/attachments` (multipart, валидация MIME /
  размера, `SaveUpload`); `GET /api/agents/{id}/data?path=...` (отдача байтов
  для `<img>`, content-type по расширению, песочница `uploads/`);
  `SendMessageRequest` += `Attachments`, валидация пути (`IsWithinUploads`),
  прокидка в `Supervisor.Send`.
- `AgentSupervisor.Send` += `attachments` (опц. параметр в хвосте — все
  существующие вызовы не тронуты); `InboxMessage`/`ToUserChatMessage` прокидывают
  вложения; payload `message.enqueued` += пути.
- UI: `MessageView.razor` — рендер вложений (`<img>` c data-эндпоинта, alt-
  фолбэк, инлайн-стили — app.css не трогал); `AgentChat.razor` — 📎-кнопка
  (`InputFile`, `Store.SaveUpload` напрямую — Blazor Server, без HTTP), чипы
  с ✕, отправка с вложениями (можно без текста).
- Тесты: `FileAgentStoreTests` (SaveUpload round-trip + sanitization),
  `AgentSupervisorTests` (Send→conversation с attachments),
  `MultimodalOptionsTests` (Sanitize).

Отложено (бэклог волны 2): **Ctrl+V из буфера** (JS clipboard-interop — самый
«слепой» кусок, нужен живой smoke), **config/multimodal.json** (сейчас дефолты
в коде), рендер вложений в workspace-ноде (проверить: MessageView общий —
должно работать, но живьём не проверял).

**Волна 3 (агент→агент, send_message) — ГОТОВА (2026-12-10).** Проверки:
build 0 errors; Core 561/561, Host 114/114. Что сделано:

- `SendToAgentTool` (ManagementTools.cs): схема += `attachments` (массив
  data-root-путей); валидация каждого пути — строго внутри `agents/<отправителя>/`
  (песочница, traversal отсечён), whitelist картинок по расширению
  (png/jpeg/gif/webp → MIME), размер из файла если резолвер доступен; любой
  невалидный путь → `Error`, сообщение НЕ уходит (без частичной отправки).
  Прокидка в `Supervisor.Send(..., attachments:)`.
- Тесты: `SendToAgent_WithAttachment_ValidPath_EnqueuesAttachments` (валидный
  путь → inbox получателя с attachments), `..._OutsideSenderDir_Error` (путь
  чужого агента отвергнут), `..._NonImage_Error` (.txt отвергнут).

**«Глаза модели» (read_file картинки → image-часть) — ОТЛОЖЕНО** (решение
владельца 2026-12-10: волна 3 без «глаз»). Открытый вопрос из плана остаётся:
механика через инжект user-сообщения после tool-результата (tool-роль картинку
нести не может). Вернуться, если понадобится.

**Известное ограничение (волна 3):** при агент→агент вложение остаётся в
каталоге ОТПРАВИТЕЛЯ (`agents/<sender>/uploads/...`). Модель получателя картинку
видит (resolver читает по data-root), но UI получателя не отрендерит
(data-эндпоинт песочится `agents/<recipient>/uploads/`). Полноценный rendering —
только если копировать файл в каталог получателя (не делал; бэклог).

**Волна 0** (bytes-хранение/data-эндпоинт/рендер) фактически закрыта волной 2
для мультимодальных нужд; кликабельность tool-attachment'ов (тег
`<attachment path>`) — остаётся за TOOL_VISIBILITY волной 2 соседнего чата.

**Волна 4 (компакция) — ГОТОВА (2026-12-10).** Проверки: build 0 errors;
Core 562/562, Host 114/114. Что сделано:

- `ContextCompactor.EstimateTokens` += опц. параметр `imageTokenEstimate`
  (дефолт 1024): на каждое вложение начисляется фиксированная оценка поверх
  chars/4 — иначе «текст маленький, картинок много» никогда не триггерил
  компакцию.
- `AgentSupervisor` += опц. параметр конструктора `MultimodalOptions?`
  (не ломает существующие вызовы/тесты); `MaybeCompactAsync` прокидывает
  `_multimodal?.ImageTokenEstimate ?? 1024` в оценку. `Program.cs` передаёт
  зарегистрированный `MultimodalOptions`.
- Сброс вложений при компакции НЕ потребовал кода: `CompactAsync` уже отбрасывает
  суммаризированную область (заменяется сводкой) и копирует хвост как есть —
  значит старые картинки исчезают, свежие (в хвосте) сохраняются. Цель волны
  достигнута существующей логикой.
- Тест: `EstimateTokens_CountsImageAttachments` (дефолт + кастомная оценка).

**Паритет workspace-нод (2026-12-11).** Кнопка прикрепления картинок
появилась и в нодах канваса `/workspace` (Workspace.razor) — раньше 📎 был
только на странице чата агента. Что сделано: 📎-лейбл (`InputFile`, тот же
whitelist `MultimodalOptions` и лимит, байты через `Store.SaveUpload` —
прямой вызов стора без HTTP), чипы вложений с ✕ над футером ноды
(`.ws-attach-chips` в app.css), `SendAsync` ноды отправляет с вложениями
(можно без текста; Enter тоже), после отправки чистятся драфт и вложения.
Рендер вложений в истории ноды — общий `MessageView`, работает как в чате.
Проверки: build 0 errors; Core 701/701, Host 115/115 зелёные.

**Итог: волны 1–4 реализованы.** Осталось в бэклоге (осознанно отложено):
Ctrl+V из буфера (JS clipboard), config/multimodal.json, «глаза модели»
(read_file картинки → image-часть), копирование вложений при агент→агент в
каталог получателя (для рендера в его UI), рендер вложений в workspace-ноде
(живьём не проверялся).

**Волна 5 (файлы любого типа в чате + Ctrl+V для всех файлов) — ГОТОВА
(2026-12-17).** Недоработки юзабилити (паттерн QP `MessageCommandsViewModel.
AttachFiles`/`ChatViewModel.SendNowAsync`). Что сделано:

- **Ctrl+V — любой файл из буфера** (раньше только `image/*`): scroll.js
  шлёт все file-итемы на сервер; текст/выделение по-прежнему вставляются
  обычно. Два режима привязки: пер-элементный (`chatPaste.attach` — страница
  чата) и page-level (`chatPaste.attachPage` + атрибут `data-paste-agent` на
  textarea — страницы с несколькими композерами; JS маршрутизирует файл
  нужному агенту через `OnPastedFileForAgent(agentId, …)`).
- **Кнопка 📄 рядом с 📎** на ВСЕХ трёх страницах композера (AgentChat,
  Agents, Workspace): выбор файлов ЛЮБОГО типа, мультивыбор (лимит 20) —
  фолбэк «вдруг Ctrl или V сломаны».
- **Не-картинки — анонсом `<attachment path="абсолютный">`** в тексте
  сообщения (тот же тег, что у автокаппинга AgentLoop и McpSelection):
  агент читает файл read_file'ом (абсолютные пути тулзой разрешены). В
  `ChatAttachment`/`MessageView` НЕ кладём — тот рендерит только `<img>`.
  Картинки-whitelist — как раньше (multimodal image-часть).
- **Общее ядро — `ChatAttachments.cs`** (Host): `NewAttachment` (байты →
  uploads/ → чип; фолбэк имени/MIME), `PrepareSend` (разделение при
  отправке), `MaxFilesPerPick`. Три страницы ходят через один путь.
- **Кнопка «отменить ход» — из верхнего тулбара чата в нижний ряд** к
  ▶/«Отправить» (паттерн QP ChatView.xaml: нижний тулбар действий; ⏹
  disabled вне Running). Управление активностью чата — в одном месте.

Ограничение «не-image MIME отклоняется» (см. «Осознанно НЕ делаем») снято
для human-чата: файл не инлайнится в запрос, а анонсируется — движки при
чём. Агент→агент (`send_to_agent`) по-прежнему только картинки-whitelist.
Стоп-виджеты нод канвы (toolbar «stop») и карточек /agents не трогал —
это per-node контролы, не тулбар чата. Проверки: build 0 errors,
0 warnings; dotnet test зелёный.

**Фоллоу-ап по фидбэку владельца (2026-12-17):** стоп-виджет ноды канвы
перенесён из хедера в композер ноды (футер `ws-node-footer`, паттерн
[Отправить][▶][⏹] — как в чате агента; ⏹ disabled вне Running); виджет
«stop» удалён из реестра тулбаров и из config/toolbar.json. Карточки
/agents не тронуты. Кнопка отправки во всех композерах — слева в группе
действий ([Отправить][▶][⏹]).

## Проблема / текущее состояние

Сейчас мультимодальность отсутствует на всех слоях:

1. **Домен**: `ChatMessage.Content` — строка (`ChatMessage.cs:24`),
   `InboxMessage(Text, From, ReceivedAt)` (`InboxMessage.cs:7`) — только текст.
2. **Клиент**: `OpenAiLlmClient.BuildMessage` (`OpenAiLlmClient.cs:201-235`)
   всегда шлёт `content` строкой; parts-массивов не знает.
3. **Загрузка**: UI-путь — `AgentChat.razor:966-979` → `Supervisor.Send(id,
   draft, "human")`; HTTP-путь — `POST /api/agents/{id}/messages`
   (`Api.cs:259-286`, `SendMessageRequest(Text, From)`, `Api.cs:360`).
   Файлы приложить некуда.
4. **Attachment'ы сегодня** — только артефакты тулз: автокаппинг крупного
   вывода в `data/agents/<id>/attachments/` + тег `<attachment path="...">`
   (`AgentLoop.cs:269-310`, `FileAgentStore.SaveAttachment:148`). В чате тег —
   обычный текст, кликнуть некуда; бинарного хранения нет
   (`SaveAttachmentBytes` не существует).
5. **Отдача файлов**: `/api/agents/{id}/file` (`Api.cs:224-230`) отдаёт JSON
   `{path, content}` — текстовый; `AgentFileService.ReadDataFile:130` бинарники
   отклоняет (NUL-проба, `AgentFileService.cs:161-169`). Для `<img>` нужен
   raw-bytes эндпоинт.
6. **Соседи**: `AgentMarkdown.cs:91` уже whitelist'ит `data:image/(png|jpeg|gif|webp|…)`
   в markdown-рендерере — MIME-whitelist согласуем с этим.
7. `PromptSnapshot.Render` (`PromptSnapshot.cs:11-13`) обязан честно
   соответствовать wire-формату — при появлении parts снапшот надо расширить.

## Wire-формат (v1/chat/completions)

Канонический формат OpenAI, который поддерживают кастомные движки владельца:

```json
{
  "role": "user",
  "content": [
    { "type": "text", "text": "[сообщение от human] Что на скриншоте?" },
    { "type": "image_url", "image_url": { "url": "data:image/png;base64,iVBORw0..." } }
  ]
}
```

Правила (все — жёсткие):

1. **Нет вложений → `content` строкой**, побайтово как сегодня. Массив — только
   когда в сообщении есть картинки. Это обратная совместимость и для серверов,
   и для старых тестов.
2. **Только data URL.** Движок не ходит за http-ссылками; хост и так localhost.
3. **Картинки только в `user`-роли.** Tool-сообщение картинку нести не может —
   отсюда паттерн «глаз модели» (волна 3): tool-текст + инжект user-сообщения.
4. Text-часть первой; если `Content` пуст — text-часть не дублируем (одни
   image-части).
5. `detail` (auto/low/high) НЕ шлём — не нужен.
6. MIME — из whitelist (png/jpeg/gif/webp), в data URL точный mime.
7. Assistant-сообщения с картинками не генерируем (бэклог).

## Доменная модель

### ChatAttachment (новый, `Core/Chat/ChatAttachment.cs`)

```csharp
public sealed class ChatAttachment
{
    /// <summary>Путь ОТНОСИТЕЛЬНО data-root: agents/<id>/uploads/<file>.
    /// Относительность — portable history.jsonl (переезд data-каталога не
    /// ломает старые сообщения) и единый resolver для клиента.</summary>
    public required string Path { get; init; }
    public required string Mime { get; init; }
    public long SizeBytes { get; init; }
    public string? Caption { get; init; }
}
```

### ChatMessage

`public List<ChatAttachment>? Attachments { get; set; }` — nullable по
устоявшемуся паттерну проекта («старая история читается как null»: `Reasoning`,
`From`, `Usage`, `Timestamp`). `Content` остаётся строкой — что видит модель и
UI-текст; вложения — отдельный список. history.jsonl: старые файлы без поля →
null, round-trip не ломается.

### InboxMessage

`record InboxMessage(string Text, string From, DateTimeOffset ReceivedAt,
IReadOnlyList<ChatAttachment>? Attachments = null)` — optional-параметр в
хвосте; старые inbox.jsonl десериализуются в null.

### Хранилище

- Загрузки человека: `data/agents/<id>/uploads/` (отдельно от `attachments/` —
  там артефакты тулз). Имя файла: `<yyyyMMdd-HHmmss>_<guid8>_<original>` —
  коллизии исключены, оригинал виден.
- `IAgentStore.SaveUpload(agentId, fileName, bytes) → string` (data-root-
  относительный путь) + реализация в `FileAgentStore` (рядом с `SaveAttachment`,
  песочница `AgentDir`, traversal-гард). Бинарный вариант `SaveAttachmentBytes`
  из TOOL_VISIBILITY волна 2 — если та уже легла, переиспользовать её механику.
- В history/inbox — ТОЛЬКО ссылки (path/mime/size). Base64 на диск не пишем.

### Чтение байтов на wire-границе

`OpenAiLlmClient` получает опциональный resolver `Func<string, byte[]?>`
(data-root-относительный путь → байты; host провязывает один раз с data-каталогом
в `Program.cs:139-144`, где клиенты кэшируются по baseUrl). Resolver отсутствует
или файла нет → деградация (ниже), не исключение. Домен про файлы не знает —
guard-тесты слоёв целы (путь для домена — просто строка).

### Vision-флаг и деградация

- `ServerEndpoint.Vision` (bool, дефолт **false** — «не знаем», как
  `ContextLimit=0` в `ServerEndpoint.cs:24`). В стэке владельца все движки с
  зрением — в `servers.json` ставится `"Vision": true` явно (отмечено в волне 1).
- Флаг прокидывается в `OpenAiLlmClient` при конструировании (клиент
  пер-endpoint'ный, `Program.cs:139`).
- **Деградация** (vision=false ИЛИ resolver null ИЛИ файл пропал): image-часть
  не шлётся; в text-часть добавляется строка `[изображение недоступно: {path}
  ({size})]`; `ILogger` warning. Запрос НЕ падает — пул с fallback не должен
  умирать из-за сервера без зрения. История и UI картинку показывают как есть
  (файл на диске) — деградирует только запрос к модели.

## Волна 0 — предпосылки (пересечение с TOOL_VISIBILITY волна 2)

Если TOOL_VISIBILITY волна 2 уже реализована — эти пункты ПРОПУСКАЕМ (берём
её результаты). Иначе — делаем здесь:

- `IAgentStore.SaveAttachmentBytes` + `FileAgentStore` (bytes-хранение).
- Raw-bytes эндпоинт `GET /api/agents/{id}/data?path=...`: content-type по
  расширению, песочница `agents/<id>/` (копия логики `AgentFileService.
  ReadDataFile`, traversal отсечён), API-key как у остальных `/api/*`.
- Рендер attachment'ов в `MessageView.razor`: картинка → `<img loading="lazy">`
  с onerror → fallback-глиф + подпись пути (QP-паттерн: никогда чёрный бокс);
  не-картинка → «📎 полный вывод» ссылка на data-эндпоинт.

Тесты: round-trip bytes + traversal-гарды (по образцу тестов `SaveAttachment`);
юниты рендера-хелпера. Живой smoke: картинка рендерится, битая — глиф.

## Волна 1 — ядро: attachments в сообщениях и запросах

Файлы: новый `Core/Chat/ChatAttachment.cs`; `ChatMessage.cs`; `InboxMessage.cs`;
`Core/Slots/ServerEndpoint.cs` (+`Vision`); `Infrastructure/Llm/OpenAiLlmClient.cs`
(resolver + vision в конструкторе, parts в `BuildMessage`); `Core/Chat/PromptSnapshot.cs`
(честный рендер: строка `[image: {path}]` на attachment); `Program.cs` (провязка
resolver/vision); `config/servers.json` (задокументировать `Vision: true`).

- `BuildMessage`: если `Attachments` пуст/null — строковый content (как сегодня,
  байт-в-байт). Иначе — массив: text-часть (если `Content` не пуст) + image_url-
  части (data URL из resolver'а; MIME — из `Attachment.Mime`).
- Шов на будущее (не реализовывать): диспетч по MIME — `text/*` когда-нибудь
  станет text-частью файла; сейчас не-image MIME на входе отсекается загрузкой.
- `PromptSnapshot.Render` — дописывается под parts (иначе «что модель реально
  видела» врёт).

Тесты (infra-юниты на `BuildMessage`/`BuildPayload`):
- без attachments → content строка (регрессия: старый JSON не меняется);
- с attachments → массив, text первым, data URL с правильным mime/base64;
- resolver null / файла нет / vision=false → заглушка вместо image-части;
- tool-роль не меняется никогда;
- Core: round-trip history.jsonl с attachments и СТАРЫЙ файл без поля → null;
  inbox.jsonl старый → Attachments null; guard-тесты слоёв зелёные.

## Волна 2 — человек → агент: загрузка и UI

Файлы: `Api.cs` (upload-эндпоинт, `SendMessageRequest`), `AgentSupervisor.cs`
(`Send`-перегрузка, `ToUserChatMessage`, `DequeueInboxMessage`),
`AgentChat.razor` (📎, Ctrl+V, чипы), `MessageView.razor` (рендер — волна 0),
новый `wwwroot/chat-attachments.js` (clipboard), `Core/Tools/ToolLimitsOptions.cs`-
по образцу новый `MultimodalOptions` + стор (`config/multimodal.json`,
создаётся с дефолтами при первом старте, конвенция `ToolLimitsStore`).

- **Загрузка отдельно от сообщения** (два шага, не multipart-сообщение):
  `POST /api/agents/{id}/attachments` (multipart, поле `file`) → валидация
  (MIME-whitelist из `MultimodalOptions`, размер ≤ `MaxUploadBytes` дефолт
  10 МБ) → `SaveUpload` → `201 { path, mime, size, name }`. API-key — как у
  всех `/api/*`.
- `SendMessageRequest` += `Attachments: List<AttachmentRef>?`. Сервер
  валидирует КАЖДЫЙ путь: строго внутри `agents/<id>/uploads/`, файл существует,
  MIME из whitelist (клиенту не верим). Затем `Supervisor.Send(id, text, from,
  attachments)`.
- `Supervisor.Send` — перегрузка с attachments; `InboxMessage` их несёт;
  `ToUserChatMessage` прокидывает в `ChatMessage.Attachments` (текстовый
  префикс `[сообщение от ...]` не меняется). Event `message.enqueued` —
  добавить пути вложений в payload.
- **UI**: 📎-кнопка (`InputFile accept="image/*"`) → upload → чипы под полем
  ввода (миниатюра, имя, размер, ✕); Ctrl+V из буфера — JS-хелпер
  (`chat-attachments.js`: clipboard → blob → base64 → POST upload → callback в
  Blazor) по QP-паттерну steal-list («никогда не чёрный бокс»). Отправка —
  чипы уходят в `SendMessageRequest`/`Send`.
- Workspace-нода (`Workspace.razor`): если рендерит сообщения independently от
  `MessageView` — те же правила рендера вложений (проверить при реализации).

Тесты: Host — upload-эндпоинт (отказ на не-image MIME, отказ на превышение
размера, путь вне uploads → 400); `SendMessageRequest` с вложениями доходит до
`InboxMessage` (e2e на скриптованном LLM: conversation содержит
`ChatMessage.Attachments`). Живой smoke: вставка картинки → чип → отправка →
агент получил (vision-эндпоинт) → миниатюра в истории.

## Волна 3 — агент → агент и «глаза модели»

- **Agent→agent**: `send_message` (`ManagementTools.SendToAgentTool`) += опц.
  параметр `attachments` (массив data-root-путей). Валидация строгая: файл
  существует, лежит внутри `agents/<отправителя>/` (uploads или attachments),
  MIME-image, размер в лимите. Дальше — тот же путь InboxMessage. Принимающий
  агент видит картинки, если его endpoint с vision; иначе заглушка (волна 1).
- **«Глаза модели»** (read_file картинки → картинка в контекст) — ОТКРЫТЫЙ
  ВОПРОС, подтвердить с владельцем при старте волны; можно отложить в бэклог.
  Механика: `read_file` по image-файлу не падает, а возвращает текст
  `[изображение приложено: {path}]`; runtime сразу инжектит user-сообщение с
  этой attachment-частью (tool-роль картинку нести не может — правило 3).
  Альтернатива «не делать» тоже валидна: агент и так может прочитать файл как
  текст/метаданные.

Тесты: send_message с вложениями (валидные/путь вне песочницы/не-image →
отказ); e2e: сообщение агента A агенту B с картинкой → B conversation имеет
attachments. Глаза (если делаем): read_file image → tool-текст + инжект.

## Волна 4 — компакция и токены

Файлы: `Compaction/ContextCompactor.cs`, `MultimodalOptions`.

- Оценка токенов сейчас chars/4 (`ContextCompactor.cs:75`) — картинки в неё не
  попадают. Добавить на каждое attachment-сообщение фиксированную оценку
  `ImageTokenEstimate` (дефолт 1024, настраиваемо).
- Компакция: в суммаризированной области `Attachments` сбрасываются в null
  (текст-контент сохраняется — история не рвётся); хвост, остающийся дословно,
  сохраняет картинки. Картинки — самые дорогие и самые «протухающие» данные.
- Капов на количество картинок НЕ вводим (движки владельца не лимитируют);
  ограничивает только контекст, им компакция и занимается.

Тесты: оценка токенов с attachments; компакция сбрасывает Attachments в
суммаризированной области и сохраняет в хвосте.

## Конфигурация

- `servers.json`: `Vision` (bool, дефолт false). Стэк владельца — vision везде:
  выставить `"Vision": true` на всех vision-эндпоинтах (задокументировать в
  волне 1; иначе молчаливая деградация — видна по warning'ам и заглушкам).
- `config/multimodal.json` (новый, дефолты создаются при старте):
  `MaxUploadBytes` (10 МБ), `AllowedMimeTypes` (png/jpeg/gif/webp),
  `ImageTokenEstimate` (1024). Стор по образцу `ToolLimitsStore`.

## Тесты (сводно)

- **Core**: ChatAttachment round-trip; history.jsonl со старым и новым форматом;
  inbox.jsonl старый → null; guard-тесты слоёв.
- **Infra**: BuildMessage — строка без вложений (регрессия), parts с вложениями,
  data URL/mime, деградация (resolver null, файла нет, vision=false), tool-роль
  нетронута.
- **Host**: upload-валидация (MIME/размер/traversal); SendMessageRequest с
  вложениями; Supervisor.Send → InboxMessage → conversation; PromptSnapshot
  рендерит `[image: ...]`.
- **e2e (скриптованный LLM)**: user-сообщение с attachments доходит до
  conversation; компакция сбрасывает.
- Конвенция репозитория: build 0 errors, `dotnet test` зелёный, живой smoke
  страниц (/agents/{id}/chat) после каждой волны.

## Осознанно НЕ делаем (бэклог)

- **Аудио/видео** (`input_audio`, видео-кадры) — скоуп только картинки.
- **PDF/`file`-части** — движки не гарантируют; текстовые файлы когда-нибудь
  инлайнятся как текст (шов: MIME-диспетч в BuildMessage), сейчас загрузка
  не-image MIME отклоняется с внятной 400.
- **http(s)-URL вместо data URL** — движок не ходит за URL'ами.
- **Размеры картинок в ChatAttachment** (w/h) — превью через CSS; токен-оценка
  фиксированная. Вернуться, если понадобится точная оценка.
- **Кап на количество картинок в сообщении** — движки владельца не лимитируют.
- **`detail` (auto/low/high)** — не шлём.
- **Генерация картинок ассистентом** — нет генеративного контура.
- **Редактирование/удаление загруженных вложений из UI** — файлы живут в
  uploads/, чистка вручную; API удаления — бэклог.

## Документация после реализации

- **DESIGN.md**: §5.1 — wire-формат (parts, data URL, правило «строка без
  картинок», vision-флаг и деградация); §7 — inbox с attachments; §16.5 —
  компакция и токен-оценка картинок.
- **README.md**: буллет фичи («картинки в чат: вставка из буфера, 📎,
  мультимодальные запросы к vision-эндпоинтам»).
- **TOOL_VISIBILITY.md**: пометка пересечения (волна 2 vs волна 0 этого плана —
  что легло от кого).
- Этот план → «реализовано» с итогами проверок.