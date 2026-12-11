# MCP — клиент Model Context Protocol для тулз агентов

> **Статус: волны 1+2+3 реализованы (2026-12-11).**
> Волна 1: McpClient (stdio+http), McpOptions/McpServerConfig, McpConfigStore,
> герметичный C# тест-сервер (tests/Shoggoth.Mcp.TestServer) — 20 тестов.
> Волна 2: пререквизиты реестра (TryRegister/UnregisterWhere), McpServerManager
> (ленивый реконнект, reload, ServersChanged), McpToolRegistrar/McpTool,
> mcp_status/mcp_reload, host-композиция (Program.cs) — 13 тестов.
> Волна 3: вкладка «MCP» в настройках (таблица серверов, форма add/edit, вкл/выкл
> с immediate-применением, «тест»/«править»/«удалить», «Переподключить все»,
> опции таймаутов), ConfigPaths.McpFile — тултипы-семантика везде (QP-паттерн).
> Смоук: хост стартует с пустым конфигом (/health 200, stderr чист) и с
> реальным MCP-сервером в конфиге ('smoke' подключён: 3 тулза, /settings 200).
> Полный прогон: 955 тестов (Core 840 + Host 115).
>
> Источник: исследование `docs/internal/research/qwenplayground/mcp-inventory.md`
> (карта QP Mcp-подсистемы, грабли, тесты). Пререквизиты зафиксированы в
> DESIGN.md §20.5 заранее: «реестр (TryRegister/UnregisterByPrefix/volatile-
> снапшот) + динамические определения». Решение владельца (2026-12-11):
> «MCP уже важно» — волна после TOOL_EXPANSION; «не забудь красивые настройки».

## Зачем

Агенты Shoggoth работают с репозиториями через руки (файлы/shell/git/PTY). Внешние
специализированные возможности (Blender, Unity, HuggingFace, тест-серверы, базы данных,
браузер-автоматизация) — это MCP-серверы. Один раз настроенные, они становятся тулзами
всех агентов проекта без написания кода под каждый инструмент. Критерий отбора тулз
(tools-inventory §1: «specialized-тулзы не берём») здесь не действует: MCP — это
инфраструктура расширяемости, а не набор тулз.

## Решения (предложения владельца — подтвердить)

1. **Без полок в v1.** QP гейтит MCP-тулзы полкой `ToolGroup.Mcp` (экономия ~2k токенов
   промпта). У нас полок нет; v1: MCP-тулзы видны как обычные тулзы реестра, профили
   фильтруют их `AllowedTools`/`DeniedTools`. Расширение: `DeniedTools`/`AllowedTools`
   с суффикс-маской (`blender_*`) — мелкое дополнение ToolPolicy, чтобы выключать
   сервер целиком по префиксу. Полки — отдельная волна, если промпт раздуется.
2. **Конфиг глобальный**: `config/mcp.json` (паттерн ToolLimitsStore: битый файл →
   дефолты + предупреждение, хост не падает). Серверы — машинные ресурсы (Blender/Unity
   не зависят от проекта). Per-project конфиг/переопределение — v2. Регистрация тулз:
   во все живые реестры проектов (контейнеры); пауза проекта соединения не трогает
   (они idle и слоты не жрут).
3. **Без фонового авто-реконнект-лупа в v1.** QP-луп (30 с) только добавляет соединения
   и имеет граблю «runtime-disable не отключает» (§6.8 инвентаря). У нас: ленивый
   реконнект при вызове (GetOrReconnect) + `mcp_reload` для конфига. Меньше движущихся
   частей; прозрачно для агента (следующий вызов переподключится сам).
4. **Код в Core** (`Core/Mcp/`): клиент/менеджер/регистратор/тулзы — чистый BCL
   (Process, HttpClient, Json), guard-тесты слоёв не нарушаются (QP держит MCP в Core).
   Конфиг-стор (файловый IO) — `Infrastructure/Config/McpConfigStore.cs` (как ToolLimitsStore).
5. **Сплит `{server}_{tool}` не делаем**: замыкание каждой тулзы захватывает пару
   (serverName, toolName) — латентный баг QP (сплит по первому `_` ломает сервера
   с `_` в имени, §6.2 инвентаря) становится невозможным по построению.
6. **Тесты герметичные**: http-транспорт — HttpListener-фейк (паттерн QP
   McpHttpClientTests); stdio — маленький C# тест-сервер (консольный проект, спавнится
   через dotnet) вместо python-skip QP. Никаких внешних зависимостей в гейте.
7. **Image-блоки MCP-результатов в v1 игнорируются** (поведение QP). Стейджинг в
   мультимодальность (механизм `ToolContext.StageImage` уже есть из load_image) — v2.
8. **Аргументы форвардим как есть**: `tool_calls.arguments` модели — JSON-строка;
   парсим в JsonNode и отдаём в `tools/call.arguments` — типы модели сохраняются.
   Coercion по схеме (грабля QP §6.1) не нужна: наш путь OpenAI-compatible не стрингифицирует.

## Волна 1 — протокол и конфиг (Core + Infrastructure) — ✅ 2026-12-11

- `Core/Mcp/McpServerConfig.cs` — POCO: Name, Enabled, Transport ("stdio"|"http"),
  Command, Args, Env, Url, Description. Валидация (порт QP SetSettingTool):
  имя `^[a-z][a-z0-9_]*$`, уникальность, transport-детали.
- `Core/Mcp/McpClient.cs` — порт QP McpClient (745 строк → у нас ~500 без WPF-хвостов):
  - stdio: процесс (ArgumentList, env), построчный JSON-RPC, **stderr-pump обязателен**
    (лог `logs/mcp/<server>.stderr.log`, ротация 1 МБ, in-memory хвост 8 КБ),
    матчинг по id, skip-строки с диагностикой (одноразовое событие),
    `tools/list_changed` → флаг → рефетч после текущего запроса;
  - http: POST, `Mcp-Session-Id`, 202/пустое тело → null, SSE `data:`-скан, не-2xx →
    McpException с кодом;
  - handshake 15 с (initialize → notifications/initialized → tools/list), kill-дерево
    на ЛЮБОМ пути отказа;
  - `tools/call` с таймаутом (конфиг, дефолт 300 с — не 1860 QP: у нас нет их relay);
  - DisposeAsync: stdin → WaitExit(3 с) → tree-kill; await pump кап 2 с;
  - ExtractText: text-блоки; isError → "Error: …"; нет content → result-узел JSON.
- `Core/Mcp/McpOptions.cs` — HandshakeTimeoutSeconds (15), CallTimeoutSeconds (300),
  StderrLogMaxBytes (1 МБ), StderrTailBytes (8 КБ).
- `Infrastructure/Config/McpConfigStore.cs` — `config/mcp.json`:
  `{ "servers": [...], "options": {...} }`; Load (битый → дефолты + warning), Save.
- Тесты: McpHttpClientTests-паттерн (HttpListener-фейк: normal/SSE/hang/500/202),
  McpClient stdio-тесты на C# тест-сервере (handshake, skip-уведомления, stderr-дедлок,
  kill на таймауте, dispose-кап).

## Волна 2 — жизненный цикл и регистрация — ✅ 2026-12-11

- Пререквизиты реестра (§20.5): `InMemoryToolRegistry` → `TryRegister` (bool, без throw),
  **`UnregisterWhere(Func<ITool,bool>)`** — ОТКЛОНЕНИЕ от плана: вместо
  `UnregisterByPrefix` (QP-паттерн) очистка с проверкой типа. Причина: префиксная
  очистка `{server}_` молча съела бы builtin'ы при сервере с совпадающим префиксом
  (сервер «git» снёс бы git_status/git_diff/git_log/git_commit — и QP-варнинг о
  коллизии стал бы недостижим). С type-aware очисткой builtin выживает, а коллизия
  честно варнингится. `Definitions` — on-demand вычисление (наш масштаб ~30 тулз;
  volatile-снапшот QP — оптимизация под их размер, не нужна).
- `Core/Mcp/McpServerManager.cs` — ConnectAll/Connect/Disconnect/DisconnectAll,
  ленивый `GetOrReconnectAsync`, `CallToolAsync(server, tool, argsNode, ct)` с таймаутом,
  `GetAllTools()` → (namespacedName, McpToolInfo, serverName), `ReloadAsync`,
  событие `ServersChanged`; in-flight сериализация подключения через `_connecting`
  (параллельные вызовы делят один task — урок QP «await СТРОГО вне lock»).
- `Core/Mcp/McpToolRegistrar.cs` — `RegisterAll(registry, manager)`: снять ВСЕ
  MCP-тулзы (висящие от отключённых/выключенных серверов не остаются), затем
  TryRegister замыканий (захват пары server+tool); коллизия с builtin → warn+skip;
  McpException → "MCP error [code]: msg"; битый JSON аргументов → честный error.
- `Core/Mcp/McpTools.cs` — `mcp_status` (серверы: идентичность, тулзы, транспорт,
  stderr-диагностика; «не подключены» — явный ответ, не пустота) + `mcp_reload`
  (перечитать конфиг → disconnect ALL → connect enabled → отчёт connected/failed).
- Host-композиция (Program.cs): McpServerManager — синглтон хоста (ConfigProvider
  читает config/mcp.json заново — reload подхватывает правки без рестарта;
  stderr-логи logs/mcp/); тулзы mcp_status/mcp_reload — в фабрике контейнера;
  `RegisterMcpTools` (итерация по ЖИВЫМ контейнерам — утечки подписок на удалённые
  проекты нет) подписан на `ContainersChanged` + `ServersChanged`; стартовый
  ConnectAll — в фоне (handshake каждого сервера ограничен, зависший не блокирует
  старт); DI-диспоуз менеджера на shutdown (DisconnectAll → tree-kill).
- Тесты (13): реестр (TryRegister/UnregisterWhere), менеджер (connect/вызов/
  ленивый реконнект после kill процесса/reload/ServersChanged), регистратор
  (неймспейсы+исполнение, коллизия builtin выживает, чистка висящих тулз),
  McpTool (битый JSON), mcp_status/mcp_reload.

## Волна 3 — UI и политика — ✅ 2026-12-11 (политика: без масок, см. ниже)

- Settings.razor — вкладка «MCP» (между «Инструменты» и «Фоновые задачи»):
  - таблица серверов: имя, транспорт, адрес (команда+args / URL), Enabled-чекбокс
    (immediate: вкл → ConnectAsync, выкл → DisconnectAsync — без полного reload),
    статус-бейдж (подключён/нет связи/выключен, тултипы с семантикой), число тулз
    из менеджера, описание; кнопки «тест» (disconnect+connect+честный отчёт:
    тулзы или причина — QP-паттерн McpSettingsView), «править», «удалить»;
  - тулбар «Переподключить все» (manager.ReloadAsync + отчёт connected/failed);
  - форма add/edit: имя (disabled при правке), транспорт (select), команда/аргументы
    (textarea, по одному в строке)/env (KEY=VALUE по строке) для stdio, URL для http,
    Enabled, описание; валидация McpServerConfig.Validate → ошибка в статус;
  - панель «Опции MCP»: таймауты подключения/вызова (читаются на старте хоста —
    тултип честно говорит «после рестарта»);
  - источник истины — config/mcp.json: каждое действие читает файл, мутирует,
    сохраняет, применяет (Reload/Connect/Disconnect), RefreshMcp().
- ConfigPaths.McpFile + Program.cs (передача пути).
- **Политика (отклонение от плана решения 1)**: маски `blender_*` в AllowedTools/
  DeniedTools НЕ деланы — v1: точные имена тулз (ToolPolicy без изменений).
  Митигация раздувания промпта: Enabled-флаг сервера + DeniedTools точечно.
  Маски — когда реально понадобится.

## Явно не делаем в v1

- Полки/ToolGroup (решение 1; вернуться, если промпт раздуется).
- Фоновый авто-реконнект (решение 3).
- Image-блоки в мультимодальность (решение 7; v2 — механизм StageImage готов).
- Coercion аргументов по схеме (решение 8; наш путь не стрингифицирует).
- Pigeon-over-MCP (обратное направление) — не наш сценарий.
- OAuth для http-серверов (QP не делает; bearer-токены через Env/заголовки — при надобности).
- Per-project MCP-конфиг (решение 2; v2).

## Риски

- **Токены промпта**: каждый MCP-сервер — +N тулз в списке каждого хода. Митигация:
  Enabled-флаг сервера, DeniedTools-маски, mcp_status для аудита; при боли — волна полок.
- **Висячий вызов блокирует сервер** (сериальный stdio-канал): таймаут вызова (300 с) +
  честная ошибка агенту; ленивый реконнект.
- **Сироты-процессы**: kill-дерево на всех путях отказа (граф QP §6.5 — выучен кровью).
- **Битый конфиг не роняет хост**: политика ToolLimitsStore (дефолты + предупреждение).
