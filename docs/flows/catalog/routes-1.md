# HTTP и WebSocket · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/routes) · QwenShoggoth `main`

Явные маршруты Host. Приведены параметры обработчика, записи входных данных и результаты из его кода. Проверки промежуточного ПО выполняются отдельно. Для /api при настроенном ключе действует проверка X-API-Key или api-key.

## `GET /api/projects`

`()` · `src/Shoggoth.Host/Api.cs:42-43`

Результаты · `Ok`


## `POST /api/projects`

`(CreateProjectRequest request)` · `src/Shoggoth.Host/Api.cs:45-51`

Результаты · `Created`

```
CreateProjectRequest(string? Name)
```

- CreateProjectRequest · `src/Shoggoth.Host/Api.cs:997-997`

## `POST /api/projects/{id}/switch`

`(string id)` · `src/Shoggoth.Host/Api.cs:53-56`

Результаты · `NotFound, Ok`


## `PUT /api/projects/{id}`

`(string id, RenameProjectRequest request)` · `src/Shoggoth.Host/Api.cs:58-68`

Результаты · `BadRequest, NotFound, Ok`

```
RenameProjectRequest(string Name)
```

- RenameProjectRequest · `src/Shoggoth.Host/Api.cs:999-999`

## `DELETE /api/projects/{id}`

`(string id)` · `src/Shoggoth.Host/Api.cs:70-73`

Результаты · `NotFound, Ok`


## `GET /api/board`

`(string? status)` · `src/Shoggoth.Host/Api.cs:77-96`

Результаты · `BadRequest, Conflict, Ok`


## `POST /api/board`

`(CreateTaskRequest request)` · `src/Shoggoth.Host/Api.cs:98-118`

Результаты · `BadRequest, Conflict, Created`

```
CreateTaskRequest(string Title, string? Description, int Priority, string? AcceptanceCriteria)
```

- CreateTaskRequest · `src/Shoggoth.Host/Api.cs:1021-1021`

## `POST /api/board/{id}/move`

`(string id, MoveTaskRequest request)` · `src/Shoggoth.Host/Api.cs:120-143`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
MoveTaskRequest(string Status, string? Reason = null)
```

- MoveTaskRequest · `src/Shoggoth.Host/Api.cs:1023-1023`

## `POST /api/board/{id}/assign`

`(string id, AssignTaskRequest request)` · `src/Shoggoth.Host/Api.cs:145-188`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
AssignTaskRequest(string? Agent)
```

- AssignTaskRequest · `src/Shoggoth.Host/Api.cs:1025-1025`

## `POST /api/board/{id}/review`

`(string id, ReviewRequest request)` · `src/Shoggoth.Host/Api.cs:190-216`

Результаты · `BadRequest, Conflict, Ok`

```
ReviewRequest(string Verdict, string? Comments)
```

- ReviewRequest · `src/Shoggoth.Host/Api.cs:1027-1027`

## `POST /api/board/{id}/merge`

`(string id)` · `src/Shoggoth.Host/Api.cs:218-230`

Результаты · `BadRequest, Conflict, Ok`


## `POST /api/board/{id}/beautify`

`(string id, BeautifyRequest request)` · `src/Shoggoth.Host/Api.cs:236-269`

Результаты · `Accepted, BadRequest, Conflict, NotFound`

```
BeautifyRequest(string? Instruction, string? Selection, bool Reroll, string? BaseVersionId = null)
```

- BeautifyRequest · `src/Shoggoth.Host/Api.cs:1044-1048`

## `GET /api/board/{id}/versions`

`(string id)` · `src/Shoggoth.Host/Api.cs:271-275`

Результаты · `Conflict, Ok`


## `POST /api/board/{id}/versions/{vid}/select`

`(string id, string vid)` · `src/Shoggoth.Host/Api.cs:277-285`

Результаты · `Conflict, NotFound, Ok`


## `POST /api/board/{id}/versions/{vid}/hide`

`(string id, string vid)` · `src/Shoggoth.Host/Api.cs:287-295`

Результаты · `BadRequest, Conflict, Ok`


## `PUT /api/board/{id}/description`

`(string id, EditDescriptionRequest request)` · `src/Shoggoth.Host/Api.cs:298-315`

Результаты · `Conflict, NotFound, Ok`

```
EditDescriptionRequest(string? Text)
```

- EditDescriptionRequest · `src/Shoggoth.Host/Api.cs:1050-1050`

## `GET /api/background/jobs`

`()` · `src/Shoggoth.Host/Api.cs:319-323`

Результаты · `Conflict, Ok`


## `GET /api/background/jobs/{id}`

`(string id)` · `src/Shoggoth.Host/Api.cs:325-333`

Результаты · `Conflict, NotFound, Ok`


## `GET /api/agents/{id}/files`

`(string id)` · `src/Shoggoth.Host/Api.cs:337-351`

Результаты · `Conflict, Ok`


## `GET /api/agents/{id}/file`

`(string id, string path)` · `src/Shoggoth.Host/Api.cs:353-365`

Результаты · `BadRequest, Conflict, Ok`


## `GET /api/agents/{id}/browser/state`

`(string id, HttpContext ctx)` · `src/Shoggoth.Host/Api.cs:373-385`

Результаты · `NotFound, Ok`


## `GET /api/agents/{id}/browser/thumb`

`(string id, HttpContext ctx, CancellationToken ct)` · `src/Shoggoth.Host/Api.cs:387-428`

Результаты · `File, NotFound`


## `POST /api/agents/{id}/browser/navigate`

`(string id, BrowserNavigateRequest request, HttpContext ctx, CancellationToken ct)` · `src/Shoggoth.Host/Api.cs:430-457`

Результаты · `BadRequest, NotFound, Ok`

```
BrowserNavigateRequest(string? Action, string? Url)
```

- BrowserNavigateRequest · `src/Shoggoth.Host/Api.cs:1053-1053`

## `WS /ws/browser/{agentId}`

`(HttpContext http, string agentId, CancellationToken ct)` · `src/Shoggoth.Host/Api.cs:459-543`

Результаты · `WebSocket · HTTP 400 / 404`

```
BrowserInputMessage(string? Kind, string? Event, double? X, double? Y, string? Button, double? DeltaX, double? DeltaY, string? Key)
```

- BrowserInputMessage · `src/Shoggoth.Host/Api.cs:935-943`

## `GET /api/agents`

`()` · `src/Shoggoth.Host/Api.cs:547-553`

Результаты · `Conflict, Ok`


## `POST /api/agents`

`(SpawnAgentRequest request, CancellationToken token)` · `src/Shoggoth.Host/Api.cs:555-581`

Результаты · `BadRequest, Conflict, Created`

```
SpawnAgentRequest(string ProfileId, string? Name, bool Persistent, string? TaskId)
```

- SpawnAgentRequest · `src/Shoggoth.Host/Api.cs:1029-1029`

## `POST /api/agents/{id}/messages`

`(string id, SendMessageRequest request)` · `src/Shoggoth.Host/Api.cs:583-652`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
SendMessageRequest(string Text, string? From, List<AttachmentRef>? Attachments)
AttachmentRef(string Path, string Mime, long Size)
```

- SendMessageRequest · `src/Shoggoth.Host/Api.cs:1031-1031`
- AttachmentRef · `src/Shoggoth.Host/Api.cs:1037-1037`

## `POST /api/agents/{id}/attachments`

`(string id, HttpRequest request, MultimodalOptions options)` · `src/Shoggoth.Host/Api.cs:658-702`

Результаты · `BadRequest, Conflict, Created, NotFound`

```
multipart/form-data · file → { path, mime, size, name }
```


## `GET /api/agents/{id}/data`

`(string id, string path)` · `src/Shoggoth.Host/Api.cs:707-724`

Результаты · `Bytes, Conflict, NotFound`


## `GET /api/projects/{project}/agents/{id}/output/{name}`

`(string project, string id, string name, CancellationToken token)` · `src/Shoggoth.Host/Api.cs:726-734`

Результаты · `File, NotFound`


## `POST /api/agents/{id}/kill`

`(string id)` · `src/Shoggoth.Host/Api.cs:736-752`

Результаты · `Conflict, NotFound, Ok`
