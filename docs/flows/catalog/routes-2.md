# HTTP и WebSocket · Часть 2

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/routes) · QwenShoggoth `main`

Явные маршруты Host. Приведены параметры обработчика, записи входных данных и результаты из его кода. Проверки промежуточного ПО выполняются отдельно. Для /api при настроенном ключе действует проверка X-API-Key или api-key.

## `GET /api/agents/{id}/todo`

`(string id)` · `src/Shoggoth.Host/Api.cs:762-770`

Результаты · `Conflict, NotFound, Ok`


## `POST /api/agents/{id}/todo`

`(string id, TodoWriteRequest request)` · `src/Shoggoth.Host/Api.cs:772-813`

Результаты · `BadRequest, Conflict, NotFound, Ok`

```
TodoWriteRequest(List<TodoItemDto>? Todos)
TodoItemDto(string Content, string? Status)
```

- TodoWriteRequest · `src/Shoggoth.Host/Api.cs:1044-1044`
- TodoItemDto · `src/Shoggoth.Host/Api.cs:1046-1046`

## `GET /health`

`()` · `src/Shoggoth.Host/Program.cs:897-905`

Результаты · `Ok`

```
{ status, dataDirectory, restoredSessions, agents, projects, activeProject }
```


## `GET /ui/attention`

`()` · `src/Shoggoth.Host/Program.cs:910-935`

Результаты · `Json`

```
{ agent, name, kind, ts, snippet }[]
```
