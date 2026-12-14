# HTTP и WebSocket · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/routes) · QwenShoggoth `main`

Явные маршруты Host. Приведены параметры обработчика, записи входных данных и результаты из его кода. Проверки промежуточного ПО выполняются отдельно. Для /api при настроенном ключе действует проверка X-API-Key или api-key.

## `GET /api/projects`

`()` · `src/Shoggoth.Host/Api.cs:43-44`

Результаты · `Ok`


## `POST /api/projects`

`(CreateProjectRequest request)` · `src/Shoggoth.Host/Api.cs:46-52`

Результаты · `Created`

```
CreateProjectRequest(string? Name)
```

- CreateProjectRequest · `src/Shoggoth.Host/Api.cs:1001-1001`

## `POST /api/projects/{id}/switch`

`(string id)` · `src/Shoggoth.Host/Api.cs:54-57`

Результаты · `NotFound, Ok`


## `PUT /api/projects/{id}`

`(string id, RenameProjectRequest request)` · `src/Shoggoth.Host/Api.cs:59-69`

Результаты · `BadRequest, NotFound, Ok`

```
RenameProjectRequest(string Name)
```

- RenameProjectRequest · `src/Shoggoth.Host/Api.cs:1003-1003`

## `DELETE /api/projects/{id}`

`(string id)` · `src/Shoggoth.Host/Api.cs:71-74`

Результаты · `NotFound, Ok`


## `GET /api/board`

`(string? status)` · `src/Shoggoth.Host/Api.cs:78-97`

Результаты · `BadRequest, Conflict, Ok`


## `POST /api/board`

`(CreateTaskRequest request)` · `src/Shoggoth.Host/Api.cs:99-119`

Результаты · `BadRequest, Conflict, Created`

```
CreateTaskRequest(string Title, string? Description, int Priority, string? AcceptanceCriteria)
```

- CreateTaskRequest · `src/Shoggoth.Host/Api.cs:1025-1025`

## `POST /api/board/{id}/move`

`(string id, MoveTaskRequest request)` · `src/Shoggoth.Host/Api.cs:121-144`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
MoveTaskRequest(string Status, string? Reason = null)
```

- MoveTaskRequest · `src/Shoggoth.Host/Api.cs:1027-1027`

## `POST /api/board/{id}/assign`

`(string id, AssignTaskRequest request)` · `src/Shoggoth.Host/Api.cs:146-189`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
AssignTaskRequest(string? Agent)
```

- AssignTaskRequest · `src/Shoggoth.Host/Api.cs:1029-1029`

## `POST /api/board/{id}/review`

`(string id, ReviewRequest request)` · `src/Shoggoth.Host/Api.cs:191-217`

Результаты · `BadRequest, Conflict, Ok`

```
ReviewRequest(string Verdict, string? Comments)
```

- ReviewRequest · `src/Shoggoth.Host/Api.cs:1031-1031`

## `POST /api/board/{id}/merge`

`(string id)` · `src/Shoggoth.Host/Api.cs:219-231`

Результаты · `BadRequest, Conflict, Ok`


## `POST /api/board/{id}/beautify`

`(string id, BeautifyRequest request)` · `src/Shoggoth.Host/Api.cs:237-270`

Результаты · `Accepted, BadRequest, Conflict, NotFound`

```
BeautifyRequest(string? Instruction, string? Selection, bool Reroll, string? BaseVersionId = null)
```

- BeautifyRequest · `src/Shoggoth.Host/Api.cs:1048-1052`

## `GET /api/board/{id}/versions`

`(string id)` · `src/Shoggoth.Host/Api.cs:272-276`

Результаты · `Conflict, Ok`


## `POST /api/board/{id}/versions/{vid}/select`

`(string id, string vid)` · `src/Shoggoth.Host/Api.cs:278-286`

Результаты · `Conflict, NotFound, Ok`


## `POST /api/board/{id}/versions/{vid}/hide`

`(string id, string vid)` · `src/Shoggoth.Host/Api.cs:288-296`

Результаты · `BadRequest, Conflict, Ok`


## `PUT /api/board/{id}/description`

`(string id, EditDescriptionRequest request)` · `src/Shoggoth.Host/Api.cs:299-316`

Результаты · `Conflict, NotFound, Ok`

```
EditDescriptionRequest(string? Text)
```

- EditDescriptionRequest · `src/Shoggoth.Host/Api.cs:1054-1054`

## `GET /api/background/jobs`

`()` · `src/Shoggoth.Host/Api.cs:320-324`

Результаты · `Conflict, Ok`


## `GET /api/background/jobs/{id}`

`(string id)` · `src/Shoggoth.Host/Api.cs:326-334`

Результаты · `Conflict, NotFound, Ok`


## `GET /api/agents/{id}/files`

`(string id)` · `src/Shoggoth.Host/Api.cs:338-352`

Результаты · `Conflict, Ok`


## `GET /api/agents/{id}/file`

`(string id, string path)` · `src/Shoggoth.Host/Api.cs:354-366`

Результаты · `BadRequest, Conflict, Ok`


## `GET /api/agents/{id}/browser/state`

`(string id, HttpContext ctx)` · `src/Shoggoth.Host/Api.cs:374-386`

Результаты · `NotFound, Ok`


## `GET /api/agents/{id}/browser/thumb`

`(string id, HttpContext ctx, CancellationToken ct)` · `src/Shoggoth.Host/Api.cs:388-429`

Результаты · `File, NotFound`


## `POST /api/agents/{id}/browser/navigate`

`(string id, BrowserNavigateRequest request, HttpContext ctx, CancellationToken ct)` · `src/Shoggoth.Host/Api.cs:431-458`

Результаты · `BadRequest, NotFound, Ok`

```
BrowserNavigateRequest(string? Action, string? Url)
```

- BrowserNavigateRequest · `src/Shoggoth.Host/Api.cs:1057-1057`

## `WS /ws/browser/{agentId}`

`(HttpContext http, string agentId, CancellationToken ct)` · `src/Shoggoth.Host/Api.cs:460-544`

Результаты · `WebSocket · HTTP 400 / 404`

```
BrowserInputMessage(string? Kind, string? Event, double? X, double? Y, string? Button, double? DeltaX, double? DeltaY, string? Key)
```

- BrowserInputMessage · `src/Shoggoth.Host/Api.cs:939-947`

## `GET /api/agents`

`()` · `src/Shoggoth.Host/Api.cs:548-557`

Результаты · `Conflict, Ok`


## `POST /api/agents`

`(SpawnAgentRequest request, CancellationToken token)` · `src/Shoggoth.Host/Api.cs:559-585`

Результаты · `BadRequest, Conflict, Created`

```
SpawnAgentRequest(string ProfileId, string? Name, bool Persistent, string? TaskId)
```

- SpawnAgentRequest · `src/Shoggoth.Host/Api.cs:1033-1033`

## `POST /api/agents/{id}/messages`

`(string id, SendMessageRequest request)` · `src/Shoggoth.Host/Api.cs:587-656`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
SendMessageRequest(string Text, string? From, List<AttachmentRef>? Attachments)
AttachmentRef(string Path, string Mime, long Size)
```

- SendMessageRequest · `src/Shoggoth.Host/Api.cs:1035-1035`
- AttachmentRef · `src/Shoggoth.Host/Api.cs:1041-1041`

## `POST /api/agents/{id}/attachments`

`(string id, HttpRequest request, MultimodalOptions options)` · `src/Shoggoth.Host/Api.cs:662-706`

Результаты · `BadRequest, Conflict, Created, NotFound`

```
multipart/form-data · file → { path, mime, size, name }
```


## `GET /api/agents/{id}/data`

`(string id, string path)` · `src/Shoggoth.Host/Api.cs:711-728`

Результаты · `Bytes, Conflict, NotFound`


## `GET /api/projects/{project}/agents/{id}/output/{name}`

`(string project, string id, string name, CancellationToken token)` · `src/Shoggoth.Host/Api.cs:730-738`

Результаты · `File, NotFound`


## `POST /api/agents/{id}/kill`

`(string id)` · `src/Shoggoth.Host/Api.cs:740-756`

Результаты · `Conflict, NotFound, Ok`
