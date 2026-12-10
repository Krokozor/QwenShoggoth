# Аудит кода Shoggoth — 2026-12-10

> **СТАТУС ИСПРАВЛЕНИЙ (тот же день):** все находки P1 (1–6) и P2 (7–14) исправлены,
> из P3 исправлены 16–20, 22–26, 28–33. Осознанно не чинены (обоснование в конце):
> 21 (AtomicFile sleep), 27 (runtime-данные в src), 15 (перф хранения — не баги).
> Проверка: `dotnet build` — 0 ошибок/предупреждений; тесты — **210/210**
> (200 существующих + 10 новых регрессионных в `AuditRegressionTests.cs`);
> smoke-сценарии харнесса (agent-turn, persistence, git-review-flow) — PASS.

**Охват:** весь `src/` (Core, Infrastructure, Host), `tools/` (Harness, Watchdog, Launcher, bootstrap.ps1), тесты, конфиги. Прочитано ~90% кодовой базы.
**Базовое состояние:** `dotnet build` — 0 ошибок, 0 предупреждений. `dotnet test` — 200/200 пройдено.

## Итоговая оценка

Код хорошего качества: чистая слоистость (Core без зависимостей от infra/UI + guard-тесты),
внимательность к деталям (AtomicFile, ArgumentList вместо shell, kill дерева процессов при
таймауте, event-sourcing, Markdig без UseHtml). Основные риски — **конкурентность**
(несинхронизированные коллекции, гонки ходов/инбокса) и **ресурсная гигиена** (HttpClient на
каждый вызов). Критичных уязвимостей нет; есть 6 находок уровня P1, которые проявятся под
нагрузкой или при unlucky-таймингах.

Легенда: 🔴 P1 — чинить скоро; 🟡 P2 — чинить при возможности; 🟢 P3 — гигиена.

---

## 🔴 P1 — Высокий приоритет

### 1. Новый `HttpClient` на каждый LLM-вызов → исчерпание сокетов
`src/Shoggoth.Host/Program.cs:84-86`, `src/Shoggoth.Core/Slots/SlotManager.cs:209-215`,
`src/Shoggoth.Core/Runtime/AgentSupervisor.cs:676-680`

`SlotManager` создаёт `OpenAiLlmClient` через фабрику `baseUrl => new OpenAiLlmClient(baseUrl)`
при **каждом** `Resolve` (т.е. на каждый ход каждого агента и на каждую компакцию). Каждый
`HttpClient` — отдельный пул соединений; клиенты не диспоузятся (`SlotLeaseLlmClient` не
реализует `IDisposable`). Под многоагентной нагрузкой — накопление TIME_WAIT-сокетов и eventual
`SocketException`.

**Фикс:** кэш клиентов на base URL (`ConcurrentDictionary<string, OpenAiLlmClient>`) или
`IHttpClientFactory`. `LlmPing` уже использует правильный паттерн (статический клиент).

### 2. `AgentSupervisor._sessions` / `_profiles` — обычные `Dictionary` без синхронизации
`src/Shoggoth.Core/Runtime/AgentSupervisor.cs:113-114`

Мутации: `Spawn` (205), `Kill` (233), `RestoreSessions` (664), `RegisterProfile`/`SyncProfiles`.
Чтения: UI-потоки Blazor (`Sessions` → `Agents.razor`, `TaskDetails.razor`), wake-задачи
(`GetSession`, `FindAgent`), тулзы. Параллельная запись/чтение `Dictionary` — гонка: possible
corruption, `InvalidOperationException: Collection was modified` при перечислении `Sessions`
(реальный путь: UI рендерит дерево агентов, в это время wake-тулза спавнит/убивает агента).
`_turnGates`/`_turnCts` — `ConcurrentDictionary`, а основные коллекции — нет.

**Фикс:** `ConcurrentDictionary` для `_sessions`/`_profiles` + снимки при перечислении
(`Sessions => _sessions.Values.ToList()`), либо единый lock.

### 3. `Kill` во время хода: агент «восстаёт из мёртвых», ход продолжает жечь токены
`src/Shoggoth.Core/Runtime/AgentSupervisor.cs:225-251` и `462-488`

`Kill` пишет `State = Dead` и удаляет сессию, но **не отменяет** текущий ход (`_turnCts`).
`finally` в `RunTurnAsync` ставит `State = Idle` и делает `SaveState` → перетирает `Dead` на
диске. После рестарта убитый агент восстанавливается. Дополнительно: worktree удаляется
(`TryRemoveWorktreeAsync`), пока ход ещё использует `WorkDir`; LLM-вызовы продолжаются.

**Фикс:** в `Kill` — `CancelTurn(id)` перед удалением; в `finally` — не сохранять состояние,
если сессия удалена из `_sessions` (или флаг `killed`).

### 4. Гвард «один ход на агента» не атомарен
`src/Shoggoth.Core/Runtime/AgentSupervisor.cs:358-363`

`if (session.Running) return Busy; session.Running = true;` — check-then-act без блокировки.
Два конкурентных вызова `RunTurnAsync` (например, `DelegateTaskTool` + wake-цикл, или UI +
wake) могут оба пройти гвард → два параллельных хода на одной сессии: совместная мутация
`Conversation` (`List<T>`), двойные LLM-вызовы, гонка `_turnCts[id]` (перезапись CTS —
`CancelTurn` отменит только последний).

**Фикс:** `Interlocked.CompareExchange` по флагу или семафор на сессию (как `_turnGates`).

### 5. Компакция может разрезать пару «assistant.tool_calls → tool-ответ»
`src/Shoggoth.Core/Compaction/ContextCompactor.cs:92-103, 154, 195-198`

`FindBoundary` считает границу чисто пропорционально (`KeepRatio`). Если хвост
(`conversation[boundary..]`) начинается с tool-сообщения без предшествующего assistant-сообщения
с `tool_calls` (или начинается с assistant с tool_calls, а его ответы ушли в сводку) — следующий
же LLM-запрос сервер отклонит (400: tool-сообщение без вызова / вызов без ответа). Ход сломается
после компакции, а компакция срабатывает автоматически на длинных разговорах.

**Фикс:** выравнивать границу вперёд до начала «группы» (assistant с tool_calls + все его
tool-ответы), как это делают агентные фреймворки.

### 6. Лимит тулзов / отмена оставляют «висячие» tool_calls в разговоре
`src/Shoggoth.Core/Agents/AgentLoop.cs:133-138` (и 141-151 при отмене)

При `toolCallsExecuted >= MaxToolCalls` цикл прерывается **посередине батча**: assistant-сообщение
с N tool_calls уже в разговоре, tool-ответов только K < N. Следующий ход отправит историю серверу →
400. Та же проблема при `OperationCanceledException` во время исполнения тулзы (ход отменён кнопкой
в UI — частый сценарий).

**Фикс:** при прерывании батча дописать placeholder-ответы (`"(cancelled)"` / `"(limit reached)"`)
на все оставшиеся tool_call_id.

---

## 🟡 P2 — Средний приоритет

### 7. Гонка inbox: потеря/дублирование сообщений
`AgentSupervisor.cs:291-313` (Send) и `375-388` (деqueue в ходе)

`Send` делает read-modify-write `inbox.jsonl` (Load → add → Save), а ход одновременно dequeues
и сохраняет. Интерливинг: Send читает `[m1]`, ход выгребает `m1` и пишет `[]`, Send пишет
`[m1, m2]` → `m1` обработается дважды. Плюс `Queue<InboxMessage>` (поле сессии, строка 30) не
thread-safe: конкурентный Enqueue (UI) + TryDequeue (ход) может повредить внутреннее состояние.

**Фикс:** lock на пару (session, store) или `ConcurrentQueue` + сериализация записи через
`FileAgentStore` с версионированием.

### 8. `ask_director` / `send_message` не персистятся
`AgentSupervisor.cs:755-756, 793`

`RouteTerminal` кладёт сообщение прямо в `Queue` цели, минуя `_store.SaveInbox` (в отличие от
`Send`). При рестарте вопросы воркеров директору и межагентские сообщения теряются, хотя
`Send` их сохраняет. Непоследовательность надёжности.

### 9. `PriorityGate`: увеличение Capacity не будит ожидающих
`src/Shoggoth.Core/Slots/PriorityGate.cs:20`, `SlotManager.cs:102-105`

`Capacity` — автосвойство; `UpdateEndpoint` (горячая правка MaxParallel в UI) может увеличить
ёмкость, но `CompleteNext` не вызывается — агенты в очереди не проснутся, пока кто-нибудь не
освободит слот. Фикс: сеттер Capacity → под lock'ом `CompleteNext()` в цикле.

### 10. `SlotManager.Wrap`: `_gates[endpoint.Id]` вне лока
`SlotManager.cs:209-215`

`ResolveEndpoint` держит lock, а `Wrap` читает `_gates` уже без него → при конкурентном
`RemoveEndpoint` possible `KeyNotFoundException`. Мелочь, но рядом с P1-пунктами чинится даром.

### 11. Half-open без ограничения пробы
`SlotManager.cs:196-207`

После cooldown **все** ожидающие агенты одновременно пойдут в Down-эндпоинт (состояние Up не
выставляется до первого успеха). Если сервер всё ещё мёртв — волна отказов сразу роняет его
снова и все слоты. Классика: пускать одну пробу, остальные ждут.

### 12. Нет аутентификации у `/api/*`, `AllowedHosts: *`
`src/Shoggoth.Host/Api.cs`, `appsettings.json`

Любой, кто дотянется до порта, может спавнить/убивать агентов, слать сообщения, триггерить
мерджи и ребилд. Сейчас Kestrel дефолтно на localhost (лаунчер явно ставит
`ASPNETCORE_URLS=http://localhost:5080`), так что риск ограничен, но стоит: (а) зафиксировать
binding в README/конфиге, (б) при expose задокументировать необходимость reverse-proxy auth.

### 13. Ребилд без защиты от конкурентности
`src/Shoggoth.Core/SelfBuild/RebuildService.cs:49-56`

Два параллельных `RebuildAsync` (директор вызвал `rebuild_harness`, человек — из лаунчера/UI)
переплетут publish/test/pointer. Фикс: `SemaphoreSlim(1,1)` + отказ «ребилд уже идёт».

### 14. Git: аргументы без разделителя `--`
`src/Shoggoth.Infrastructure/Git/GitService.cs:91-99` (add paths), `79-80` (diff target),
`102-103` (branch name)

Пути/имена приходят из аргументов LLM-тулз. Значение, начинающееся с `-`, интерпретируется git
как опция (не shell-инъекция — ArgumentList это исключает — но option injection возможна:
`git add --help`, `git diff --no-index /etc/passwd .` и т.п.). Фикс: вставлять `--` перед
пользовательскими путями/целями.

### 15. Производительность хранения: полное чтение/перезапись на каждую операцию
- `KanbanService.Find` → `JsonTaskBoard.Load` → чтение всего `tasks.json` с диска на каждый
  вызов (`KanbanService.cs:201`, `JsonTaskBoard.cs:16-23`). `Find` дёргается в циклах
  (RebuildGate, UI, тулзы).
- `FileAgentStore.SaveHistory` перезаписывает всю историю целиком каждый ход
  (`FileAgentStore.cs:74-75, 150-163`) — O(n²) по длине разговора; на длинных сессиях с
  компакцией терпимо, но заметно.
- `JsonTaskBoard.Save` — read-modify-write всего файла на каждую карточку.

Не баги, но под ростом числа задач/агентов станут узким местом. Кэш в памяти + инвалидация
решат большинство.

---

## 🟢 P3 — Низкий приоритет / гигиена

16. **`AgentId` — 8 hex (32 бита), коллизия не проверяется** (`AgentId.cs:9`,
    `AgentSupervisor.cs:179-205`): при коллизии `Spawn` молча перезаписывает сессию в
    `_sessions[id]`. Дёшево добавить проверку «id уже существует → повторить генерацию».
17. **`OpenAiLlmClient.ParseChunk` — в дельте обрабатывается только первый tool-call**
    (`OpenAiLlmClient.cs:221-251`): `return` внутри `foreach` по элементам массива
    `tool_calls`. Серверы, пачкающие несколько вызовов в одной дельте, потеряют все кроме
    первого.
18. **`EnsureSuccessStatusCode` без чтения тела** (`OpenAiLlmClient.cs:45`): детали ошибки
    сервера (400 с описанием) теряются — диагностика затруднена. Читать body и класть в
    исключение.
19. **`ProfileStore.PathFor` — id профиля не валидируется как имя файла**
    (`ProfileStore.cs:14-15`): Settings.razor проверяет только пробелы; id вида `..\evil`
    выведет запись за пределы `config/profiles`. Локальный single-user сценарий, но паттерн
    лишний — валидировать regex `^[a-zA-Z0-9_-]+$` или `Path.GetFileName`.
20. **`FileEventLog.Read` без лока** (`FileEventLog.cs:42-44`): чтение во время append может
    поймать полустроку → пропуск ( JsonException swallow). Приемлемо, но lock копеечный.
21. **`AtomicFile` спит на пул-потоке** (`AtomicFile.cs:56`): `Thread.Sleep` до ~1.6 с в
    худшем случае блокирует thread pool (вызывается из async-пути SaveState/SaveHistory).
22. **`WatchdogLoop` не ловит IO-исключения `VersionPointer.Read`**
    (`WatchdogLoop.cs:45`): заблокированный current.txt уронит надзирателя.
23. **`bootstrap.ps1` пакует watchdog/launcher в фикс-каталоги** (`bootstrap.ps1:18,21`):
    если watchdog запущен — publish упадёт на locked exe. Предупреждать/останавливать.
24. **Launcher `KillProcesses` убивает все процессы с именем по машине**
    (`MainWindow.xaml.cs:223-238`): при нескольких чекаутах репозитория убьёт чужой хост.
    Точнее — по PID из `_watchdog.Id` и его потомков.
25. **`LiveHub._recent`/`_streams` не чистятся за мёртвыми агентами** (`LiveHub.cs:23-25`):
    медленная утечка за долгую сессию (кап 50 на агента, но записи агентов вечны).
26. **`TaskDetails.TaskEvents` читает весь events.jsonl на каждый рендер**
    (`TaskDetails.razor:429-433`) + `Agents.razor` перерисовывает всю страницу на каждое
    событие хаба (`Agents.razor:164`). Производительность UI при активности.
27. **Runtime-данные внутри исходников**: `src/Shoggoth.Host/data/`, `config/` (и копии в
    bin/Debug). Gitignore покрывает, но проект засорён; лучше вынести в `%LOCALAPPDATA%` или
    корень репо.
28. **Мусор в корне**: 10 файлов `smoke-*.log` — артефакты, убрать/заgitignoreить.
29. **Мёртвая регистрация**: `Program.cs:81` — `AddSingleton<ILlmClient>` никуда не
    резолвится (все клиенты идут через SlotManager). Удалить, чтобы не вводил в заблуждение.
30. **`RestoreSessions` выбирает директора по порядку перечисления каталогов**
    (`AgentSupervisor.cs:665-668`): при нескольких director-профилях/сессиях выбор
    недетерминирован. Сортировать по UpdatedAt или хранити явный флаг.
31. **`ContextCompactor.EstimateTokens` считает только `Content`** (`ContextCompactor.cs:76-85`):
    tool-вызовы и reasoning не учитываются → компакция стартует позже, чем нужно.
32. **`AgentChat.razor`: убитый агент остаётся «прикреплённым»** (`AgentChat.razor:153-163`):
    `session ??= FindSession()` держит stale-ссылку после Kill — страница показывает мёртвую
    сессию до перезагрузки.
33. **`RunWakeLoopAsync` глотает исключения fire-and-forget задач**
    (`AgentSupervisor.cs:327-342`): комментарий «агента разбудят снова» — но никто не будит;
    при не-OCE исключении сообщение может ждать следующего внешнего wake. На практике
    RunTurnAsync ловит всё само, но мёртвый код-комментарий обманывает.

---

## Что хорошо (не трогать)

- **Слоистость и guard-тесты** (`ArchitectureGuardTests`): Core не знает про infra/UI —
  редкость для таких проектов, держится честно.
- **`AtomicFile`**: уникальные temp-имена, `File.Replace`, ретраи с бэкоффом, честный
  fallback с предупреждением. Продумано.
- **Процессы**: `ArgumentList` везде (никакой shell-инъекции), kill всего дерева по
  таймауту, partial output как диагностика (`GitService`, `ProcessRunner`).
- **Безопасность UI**: Markdig без `UseHtml` — raw HTML из ответов моделей экранируется;
  `AgentFileService` отсекает path traversal и бинарники, капы на список/чтение.
- **Наблюдаемость**: event-sourcing (events.jsonl — source of truth), LastError с бейджем в
  UI (P0-видимость отказов), журнал сборок, квота тишины перед ребилдом.
- **Тесты**: 200 штук, все зелёные; есть guard-тесты, trial-merge, persistence-сценарии,
  ScriptedLlmClient как шов вместо HTTP-моков.
- **Деградация вместо краха**: битый JSON → default/пропуск с предупреждением, битая строка
  JSONL → пропуск.

## Топ-5 рекомендаций (порядок работ)

1. Кэш `HttpClient` на endpoint (P1-1) — 30 минут, снимает главный эксплуатационный риск.
2. Синхронизация `_sessions`/`_profiles` + атомарный гвард хода (P1-2, P1-4) — один заход
   по `AgentSupervisor`.
3. `Kill` = отмена хода + защита от resurrection-save (P1-3).
4. Выравнивание границы компакции и placeholder-ответы при прерванном батче тулз
   (P1-5, P1-6) — оба ломают следующий LLM-запрос, оба проявятся «само» на длинных сессиях.
5. Персист inbox для terminal-тулз + lock на inbox-операции (P2-7, P2-8).

---

## Приложение: что именно исправлено (2026-12-10)

| # | Находка | Фикс | Файл |
|---|---------|------|------|
| P1-1 | HttpClient на каждый вызов | Кэш `ConcurrentDictionary<baseUrl, OpenAiLlmClient>` в фабрике SlotManager | `Host/Program.cs` |
| P1-2 | Dictionary без синхронизации | `_sessions`/`_profiles` → `ConcurrentDictionary`; `Sessions`/`ProfileIds` — снимки; `SyncProfiles` — атомарная подмена | `Core/Runtime/AgentSupervisor.cs` |
| P1-3 | Kill воскрешал агента | `Kill` → `CancelTurn` + флаг `Killed`; запись state и в Kill, и в finally хода — под одним локом сессии (Dead не перетирается ни при каком порядке) | там же |
| P1-4 | Гвард хода не атомарен | `TryBeginTurn` на `Interlocked.CompareExchange` | там же + `AgentSession` |
| P1-5 | Компакция резала tool-группы | `AlignToGroupStart`: хвост не начинается с tool-сообщения | `Core/Compaction/ContextCompactor.cs` |
| P1-6 | Висячие tool_calls при лимите/отмене | Placeholder-ответы «(пропущено: лимит)»/«(отменено)» на все оставшиеся вызовы; не-OCE исключения реестра → «Error: …» | `Core/Agents/AgentLoop.cs` |
| P2-7 | Гонка inbox | `InboxGate` на сессию: enqueue/dequeue + персистентность атомарны | `AgentSupervisor.cs` |
| P2-8 | ask_director/send_message не персистились | `EnqueueToAgent`: lock + `SaveInbox` + `Wake` цели | там же |
| P2-9 | Рост Capacity не будил очередь | Сеттер Capacity → `CompleteNext` под локом | `Core/Slots/PriorityGate.cs` |
| P2-10 | `_gates[id]` вне лока | `Wrap` читает гейт под `_gate` | `Core/Slots/SlotManager.cs` |
| P2-11 | Half-open без пробы-одиночки | `ProbeAt` в здоровье endpoint'а: одна проба за `ProbeTimeout` | там же + `ServerEndpoint.cs` |
| P2-12 | Нет аутентификации API | Опциональный `Shoggoth:ApiKey` (заголовок `X-API-Key` / `?api-key=`) для `/api/*`; заметка в README | `Host/Program.cs`, `README.md` |
| P2-13 | Конкурентный ребилд | `SemaphoreSlim(1,1)` + отказ «уже выполняется» | `Core/SelfBuild/RebuildService.cs` |
| P2-14 | git option injection | `add -- <paths>`; отказ аргументам с `-` в diff/branch/merge | `Infrastructure/Git/GitService.cs` |
| P3-16 | Коллизия AgentId | Перевыбор id при коллизии в `Spawn` | `AgentSupervisor.cs` |
| P3-17 | Потеря tool-calls в дельте | `ParseChunks` — все элементы массива tool_calls | `Infrastructure/Llm/OpenAiLlmClient.cs` |
| P3-18 | Тело ошибки сервера терялось | Чтение body → `HttpRequestException` со сниппетом | там же |
| P3-19 | Path traversal через id профиля | `ProfileStore.IsValidId` (латиница/цифры/-/_), проверка в UI | `Infrastructure/Profiles/ProfileStore.cs`, `Settings.razor` |
| P3-20 | Read без лока | `FileEventLog.Read` под `_gate` | `Infrastructure/Storage/FileEventLog.cs` |
| P3-22 | Watchdog падал на IO pointer'а | Catch + повтор через задержку | `Core/SelfBuild/WatchdogLoop.cs` |
| P3-23 | bootstrap паковал в занятые каталоги | Проверка запущенных процессов до publish | `tools/bootstrap.ps1` |
| P3-24 | Launcher убивал чужие процессы | Kill только по префиксу пути исполняемого файла (наш run/) | `tools/Shoggoth.Launcher/MainWindow.xaml.cs` |
| P3-25 | Утечка буферов LiveHub | `PruneDeadAgents` по `SessionsChanged` | `Host/LiveHub.cs` |
| P3-26 | Полный рендер events.jsonl | Кэш событий задачи (инвалидация по Hub.Changed + throttle 1с) | `TaskDetails.razor` |
| P3-28 | Мусорные логи | `smoke-*.log` удалены, паттерн в `.gitignore` | корень |
| P3-29 | Мёртвая DI-регистрация | `ILlmClient` singleton удалён | `Host/Program.cs` |
| P3-30 | Недетерминированный директор | `RestoreSessions` сортирует по `(UpdatedAt, Id)` | `AgentSupervisor.cs` |
| P3-31 | EstimateTokens недооценивал | Учитываются Reasoning + tool_calls | `ContextCompactor.cs` |
| P3-32 | Stale-сессия в чате | `OnChanged` перерешает сессию (убитый → «не найден») | `AgentChat.razor` |
| P3-33 | Вводящий комментарий + падение на убитом агенте | `RunUntilIdleAsync` терпит отсутствие сессии; комментарий исправлен | `AgentSupervisor.cs` |

Дополнительно: компакция после хода теперь отменяется `CancelTurn`/`Kill`
(`linkedCts.Token` вместо внешнего токена).

### Осознанно не чинено (основания)

- **P3-21 (AtomicFile `Thread.Sleep`)**: перевод в async потребовал бы изменения сигнатур
  всего слоя хранилищ (`JsonFileStore.Write` и т.д.) — непропорциональный риск;
  блокировка возникает только при contention за файл (редко) и ограничена ~1.6с.
- **P2-15 (перф хранения: чтение tasks.json на каждый Find, перезапись истории)**:
  не баги; текущие масштабы (десятки задач/агентов) их не ощущают. Кэш в памяти
  потребовал бы инвалидации — отдельная задача, если масштабы вырастут.
- **P3-27 (runtime-данные в `src/Shoggoth.Host/`)**: смена дефолтного расположения
  сломала бы существующие развёртывания (`run/<version>/data`); оставлено как есть,
  каталоги и так закрыты gitignore.
- **P3-26b (Agents.razor перерисовывается на каждое событие)**: Blazor-рендер
  дерева из десятков карточек дешёв; троттлинг добавил бы задержку в live-обновления.