# Инвентаризация MCP-подсистемы QwenPlayground → план для Shoggoth

> **Статус: исследование (2026-12-11).** Источник: `V:\QwenPlayground\src\QwenPlayground.Core\Mcp\`
> (7 файлов, ~1300 строк) + тесты + docs/MCP.md. Реализация **полностью hand-rolled**:
> без MCP SDK, единственные зависимости — BCL (System.Text.Json.Nodes, Process, HttpClient).
> План переноса — `docs/internal/plans/MCP.md`.

## 1. Состав QP

| Файл | Роль |
|---|---|
| `Mcp/McpService.cs` (78 строк) | Статический холдер: `InitializeAsync` (ConnectAll + авто-реконнект + логика «no servers connected»), `ShutdownAsync`, hook `ReRegisterTools` (UI-поток; Core в реестр не лезет) |
| `Mcp/McpClient.cs` (745 строк) | Протокольный клиент на сервер: stdio + http, handshake, tools/list, tools/call, stderr-pump, kill-дерево |
| `Mcp/McpServerManager.cs` (328 строк) | Жизненный цикл всех серверов: Connect/Disconnect, ленивый реконнект, авто-реконнект (30 с), `CallToolAsync` с таймаутом 1860 с, `GetAllTools` |
| `Mcp/McpServerConfig.cs` (34 строки) | POCO конфига: Name, Enabled, Transport (stdio/http), Command, Args, Env, Url, Description |
| `Mcp/McpToolRegistrar.cs` (99 строк) | Фабрика ToolEntry из McpToolInfo: `{server}_{tool}`, TryRegister (коллизия → warn+skip), UnregisterByPrefix |
| `Mcp/McpTools.cs` (43 строки) | `mcp_status` — список серверов (имя, версия, число тулз, транспорт, stderr-лог) |
| `Mcp/McpReloadTool.cs` (79 строк) | `mcp_reload` — перечитать конфиг → отключить ВСЕ → подключить включённые → ReRegisterTools |

Тесты: `McpClientTests` (stdio, реальный python, skip без python; 3 старых бага в шапке:
stderr-дедлок, блокирующий ReadToEnd, процесс-сирота), `McpHttpClientTests` (HttpListener-фейк
сервера, 2 бага: dispose-NRE на пустом pump, `JsonNode.Parse("")` на 202).

## 2. Транспорт (hand-rolled JSON-RPC 2.0, построчный)

### stdio
- Дочерний процесс: `UseShellExecute=false`, RedirectStdInput/Output/Error, `ArgumentList`
  (не строка!), env через `psi.Environment[key]=val`.
- Фрейминг: один JSON-объект на строку. Write = `WriteLine`+`Flush` в `Task.Run`;
  Read = `ReadLineAsync` цикл.
- **stderr-pump обязателен** (не косметика): без draining-потока сервер, пишущий >~4 КБ
  в stderr, блокируется на write и вешает handshake навсегда. Pump: каждая строка →
  файл `logs/mcp/<name>.stderr.log` (ротация 1 МБ → `.1`) + in-memory хвост (бюджет 8 КБ).
- Выход процесса посреди сессии → announcement (код выхода + путь лога).
- Матчинг ответов: читаем строки, пока не придёт JSON с НАШИМ `id`. Не-JSON, не-объекты,
  уведомления (без id), server→client запросы, чужие id → log-skipped (DiagnosticsLog +
  одноразовый announcement). `notifications/tools/list_changed` → флаг
  `_toolsChangedPending` → после текущего запроса fire-and-forget `tools/list` + ReRegister.
- Таймаутов на read-цикле нет — отмена токеном вызывающего (handshake 15 с; call 1860 с).

### http («Streamable HTTP», упрощённый)
- `HttpClient` Timeout 30 с; POST полного JSON-RPC тела на `Url`;
  `Accept: application/json, text/event-stream`.
- Сессия: захват заголовка `Mcp-Session-Id` из ответа, реплей в следующих запросах.
- Не-2xx → `McpException((int)status, "HTTP {code}: {body[..200]}")`;
  **202/пустое тело → null** (уведомления; `JsonNode.Parse("")` тут падал — баг из тестов);
  `text/event-stream` → скан строк на `data: {...}`, первый JSON; иначе plain parse.
- НЕ стримящееся SSE-соединение: один запрос/ответ. Нет server→client, нет OAuth, нет ping.

### Handshake и shutdown
- Linked CTS: **15 с** на handshake + tools/list. `initialize` (protocolVersion
  "2024-11-05", clientInfo) → `notifications/initialized` → `tools/list`.
- Таймаут → `McpException(-1, "MCP handshake timeout (15s). {ProcessDiagnostics()}")`.
- `finally`: не инициализировался → `KillProcess()` — **на любом пути отказа нет сирот**.
- `tools/call`: `isError:true` → `"Error: "+text`; иначе `ExtractText` — склейка только
  `content[].type=="text"` блоков через `\n`. **Image-блоки и embedded resources молча
  игнорируются.** Нет массива content → весь result-узел компактным JSON.
- Dispose: у MCP НЕТ shutdown-запроса; `notifications/cancelled` с пустыми параметрами —
  нарушение протокола. Правильно: закрыть stdin (сервер видит EOF) → `WaitForExit(3000)` →
  `Kill(entireProcessTree: true)`. Await stderr-pump с **капом 2 с** (неограниченный await
  вешал dispose → тесты → rebuild-гейт).

## 3. Конфигурация

QP: `settings.json`, ключ `"McpServers"` — `List<McpServerConfig>`. Живые записи:
`test` (stdio python), `blender` (stdio, disabled), `hf` (http, disabled), `unity`, `rig`.

Валидация (`SetSettingTool.ValidateMcpServers`): имя `^[a-z][a-z0-9_]*$`, уникальность
(ordinal-ignore-case), transport ∈ {stdio, http}, stdio требует Command, http требует Url.

Пути применения: UI (McpSettingsView: add/remove/toggle/Test=disconnect+connect+отчёт)
или агент (`set_setting`); сами правки конфига ничего не меняют, пока не `mcp_reload`
или рестарт. **Грабля**: авто-реконнект-луп только ДОБАВЛЯЕТ/переподключает — сервер,
выключенный в рантайме, остаётся подключённым до reload/рестарта.

## 4. Регистрация тулз

- Имя: `{server}_{tool}` (без префикса `mcp_`).
- Схема: MCP `inputSchema` — как есть в `ToolDefinition.Parameters` (дефолт
  `{"type":"object","properties":{}}`).
- Механизм: НЕ IToolProvider — registrar строит ToolEntry с Execute-замыканием
  (захват toolName → `McpService.Instance.CallToolAsync`), `registry.TryRegister(entry)`
  (коллизия → false). Дубликаты: с builtin → **warn+skip** («переименуйте MCP-сервер»);
  builtin'ы сами — `Register` (throw на дубль).
- Удаление: `RegisterAll` сначала `UnregisterByPrefix(serverName + "_")` по каждому
  подключённому серверу, потом перерегистрация. Мёртвый и не реконнектившийся сервер
  оставляет свои тулзы до следующего RegisterAll/reload.
- Реестр QP: `ConcurrentDictionary` + volatile отсортированный снапшот;
  `TryRegister` (bool), `UnregisterByPrefix` (ordinal-ignore-case).
- Триггеры ReRegisterTools: mcp_reload, успех авто-реконнекта, tools/list_changed.
  Hook маршалится в UI-поток (Core в dispatcher не лезет — «AgentInteraction pattern»).

## 5. Исполнение

`AgentLoop → ToolRegistry.ExecuteDetailedAsync → замыкание → McpServerManager.CallToolAsync
→ McpClient → сервер`.

- Manager режет `{server}_{tool}` по ПЕРВОМУ `_` — **латентный баг**: валидация имён
  разрешает `_` в имени сервера, `my_server` + `tool`routes как server="my".
  (Для нас: замыкание захватывает пару (server, tool) — сплит не нужен вовсе.)
- `GetOrReconnectAsync`: живой клиент, иначе ленивый реконнект из enabled-конфига.
- Таймаут вызова **1860 с** (linked CTS; калькуляция B3: relay worst case 120+1800=1920;
  канал сериальный — висящий вызов блокирует последующие).
- Ошибки: `McpException` → `"MCP error [{code}]: {message}"`; прочее → `"Error: {msg}"`.
- OCE пробрасывается (отмена хода ≠ ошибка тулзы).
- **Сериальность stdio-канала**: один незавершённый запрос на сервер; read-цикл отбрасывает
  всё до совпадения по id.
- Результат → CapToolOutput (кап в attachments) как у обычных тулз.

## 6. Грабли (чеклист «не наступить»)

1. **Аргументы строками**: парсер QP хранит все параметры tool-вызова как raw-строки →
   MCP-сервер получает `{"a": "42"}` вместо `{"a": 42}`. QCP-зеркало чинило
   `CoerceArguments` (string→number/bool по схеме); у McpToolRegistrar коэрции НЕТ.
   У нас OpenAI-совместимый путь: `tool_calls.arguments` — JSON-строка модели, типы
   сохраняются при парсинге — грабля moot (проверить при порте).
2. Сплит по первому `_` (см. выше) — не повторять.
3. stderr-дедлок без pump — pump обязателен.
4. Dispose-hang на неограниченном await pump — кап 2 с.
5. Сироты: kill-дерево на каждом пути отказа; shutdown = stdin→3s→tree-kill.
6. 202 + пустое тело: не парсить.
7. Серийный канал + большой таймаут вызова: висящий вызов блокирует сервер.
8. Runtime-disable не отключает (авто-луп только добавляет).
9. Release-невидимость: до 2026-10-13 ошибки MCP-init были только в Debug.WriteLine —
   агент «молча работал без части способностей». Отсюда DiagnosticsLog + AnnouncementBoard.
10. NRE на пустом Env в предпросмотре промпта (KeyValuePair struct).
11. tools/list_changed: флаг + проверка после запроса (не отдельный read-цикл);
    Volatile.Read/Write из-за CS0420 с Interlocked.
12. UI-поток: реестр мутируется из фонового потока → маршалить (у нас: Blazor-хост,
    реестр per-project; LiveHub уже подписан на события).
13. Register (throw) для builtin vs TryRegister (warn+skip) для MCP.
14. Windows: npm-shims (`.cmd`/`.ps1`) не исполняются через Process.Start — указывать
    `.exe`; токены без трейлинг-newline.
15. Длинные имена тулз: OpenCode 네ймспейсит как `mcp__pigeon__<tool>` — короткие
    серверные имена + длинные алиасы.

## 7. Pigeon-over-MCP (обратное направление — справка)

QP сам экспортируется MCP-сервером (`tools/pigeon/Pigeon.Server/Mcp.cs`, ~1000 строк):
JSON-RPC 2.0 по Streamable HTTP, один `POST /mcp`, legacy-initialize ревизия
(отвечает 2025-06-18 на 2025-11-25), bearer-токены → сессии, identity `mcp:<label>-<keytail>`,
instructions-«приммер» один раз на initialize, тулзы who/channels/join/read/send/status/roles.
Для Shoggoth не релевантно (у нас свой MessageRouter/inbox), но паттерн «сервер тупой,
политика в клиентах» и trust-приммер — на будущее.

## 8. Полки (shelves)

QP гейтит ВСЕ MCP-тулзы полкой `ToolGroup.Mcp`: в промпт идут только Core + активные
полки; активация immediate (KV rebuild), деактивация staged; авто-выключение после
компакции, если тулз полки не вызывались. Соединения серверов — app-global, полка
гейтит только рекламу в промпте. Таблица «MCP Servers» в системном промпте:
`| name | status | transport | address | tools | description |`.
У Shoggoth полок нет (§20.5: «вернуться с MCP») — решение по гейтингу в плане.
