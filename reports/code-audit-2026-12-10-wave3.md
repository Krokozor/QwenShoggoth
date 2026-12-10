# Аудит кода Shoggoth — волна 3, 2026-12-10 (~12:30)

> Третья волна багхантинга. Прошлые отчёты: `code-audit-2026-12-10.md` (волна 1, всё исправлено),
> `code-audit-2026-12-10-v2.md` (второй проход: C-1/H-*/M-*), `code-audit-2026-12-10-wave2.md`
> (волна 2, P1-1…P3-26) + `wave2-validation.md`. Задача этого прохода: (а) проверить фикс-свип
> 11:13–11:54 (он закрыл находки волны 2), (б) зафиксировать статус находок v2-отчёта,
> (в) найти то, что не покрыто ни одной из предыдущих волн.

**Охват:** весь `src/` (Core, Infrastructure, Host — включая все Razor-страницы и wwwroot),
`tools/` (Watchdog, Launcher, Harness, bootstrap.ps1), тесты (обзор + регрессионные), конфиги,
фактическая раскладка `run/` на диске. Прочитано ~95% кодовой базы.

**Базовое состояние:** `dotnet build` — 0 ошибок / 0 предупреждений; `dotnet test` — **235/235**
(216 на момент волны 2 + 19 регрессионных: `Wave2RegressionTests.cs`).

---

## 1. Верификация фикс-свипа 11:13–11:54 (находки волны 2)

Все 26 находок волны 2 проверены по коду — **все исправлены**, кроме P3-25 (среда: `.git`
по-прежнему нет). Ключевые:

| # | Фикс | Подтверждение |
|---|------|---------------|
| P1-1 | Терминальная тулза добивает все вызовы батча | `AgentLoop.cs:136-147`; тест `TerminalTool_MidBatch_PadsRemainingCalls` |
| P1-2 | Kill сбрасывает DirectorId + переизбрание | `AgentSupervisor.cs:325-329, 378-388`; 2 теста |
| P1-3 | Гонка Conversation: `ConversationGate` + снимки | `AgentSupervisor.cs:65-85`; `AgentLoop.AddToConversation` (225-238); читатели — `ConversationSnapshot()` (Workspace/Agents/AgentChat/ReadAgentTool) |
| P2-4 | 4xx (кроме 408/429) не роняет endpoint | `LlmHttpStatusException.IsClientError`; `SlotManager.cs:353-359`; тест на 4 статуса |
| P2-5 | Retry + overflow-retry + детекция обрыва | `RetryingLlmClient.cs`; `AgentSupervisor.cs:604-651`; `OpenAiLlmClient.cs:117-123`; 5 тестов |
| P2-6 | Idle-таймаут стрима + таймаут аренды слота | `OpenAiLlmClient.cs:74-87`; `SlotManager.cs:364-382`; `SlotWaitTimeoutException` |
| P2-7 | Перепроверка квоты перед exit 42 | `RebuildTool.cs:55-66`; `Builds.razor:86-94` |
| P2-8 | Reject с мёртвым исполнителем | `ReviewService.cs:106-127` (IsAgentAlive + событие); `Api.cs:105-117` (catch → 400) |
| P2-9 | Гейт на задачу для ревью/мерджа | `ReviewService.cs:39-40, 65-66, 202-203` |
| P3-10/11 | Kill vs ход: флаг Killed под локом + WaitForTurnEnd (5с) | `AgentSupervisor.cs:302-319, 527-540` |
| P3-12 | Дубль ToolCallStart не затирает аргументы | `AgentLoop.cs:63-84`; тест |
| P3-13 | Таймаут HttpClient ≠ отмена пользователя | `AgentSupervisor.cs:657-663` |
| P3-14 | Diagnostics шлёт через `Supervisor.Send` | `Diagnostics.razor:199-203` |
| P3-15 | delegate_task убивает one-shot агента | `ManagementTools.cs:582-588` (Kill в finally), имя с guid-суффиксом (559-560) |
| P3-16 | Машина состояний канбана | `KanbanService.cs:83-88, 217-230`; catch в UI/API; тест |
| P3-17 | `TaskCard.Branch` удалён | поле отсутствует |
| P3-18 | Launcher: kill по префиксу пути + catch pointer'а | `MainWindow.xaml.cs:106-109, 180-190` |
| P3-19 | Watchdog убивает хост при остановке | `Watchdog/Program.cs:63-78` |
| P3-20 | SnapshotCopier: исключения только на верхнем уровне | `SnapshotCopier.cs:18-26`; тест (но см. W3-13) |
| P3-21 | Prune: pointer под IO-catch | `RebuildService.cs:152-162` |
| P3-22 | Профиль подтягивается в начале хода | `AgentSupervisor.cs:544-550` |
| P3-23 | UI: проверка живости перед Send | `Agents.razor:313-318`; `AgentChat.razor:200-204` |
| P3-24 | Seq-коллизии RenderTreeBuilder: шаг 6 + дальний диапазон | `AgentChat.razor:294-316` |
| P3-26 | Ротация events.jsonl (10 МБ, 3 архива) | `FileEventLog.cs:16-20, 57-103` |

Качество фиксов хорошее: локи и комментарии ссылаются на номера находок, регрессионные тесты
покрывают основные сценарии. Замечаний к самим фиксам нет — но часть фиксов создала новые
хвосты (W3-1, W3-13, W3-5).

## 2. Статус находок v2-отчёта (C-1/H-*/M-*)

Фикс-свип целился в волну 2; находки v2-отчёта остались в основном открытыми. Проверено лично:

- **C-1 (🔴 data/config внутри `run/<id>/`) — ОТКРЫТА, подтверждена на диске.** Все 4 каталога
  `run/<version>` содержат собственные `data/` и `config/`; `Shoggoth__DataDirectory`/
  `ConfigDirectory` не выставляются нигде (grep по `tools/` — ноль совпадений; `Program.cs:39-42`
  резолвит от `ContentRootPath`, а watchdog ставит `WorkingDirectory = каталог exe`). Каждый
  ребилд/рестарт = пустой канбан и пустая история агентов; `PruneOldArtifacts` сносит старые
  каталоги вместе с их `data/`. Самая важная открытая находка за все три волны.
- **H-1 (🔴 ToolPolicy не применяется при исполнении) — ОТКРЫТА.** `InMemoryToolRegistry.ExecuteAsync`
  исполняет любой зарегистрированный тул по имени; политика — только в `BuildToolDefinitions`
  (реклама тулз в промпте). DeniedTools воркера по-прежнему декоративны против галлюцинации
  модели/prompt-инъекции.
- **H-3 (🟠 `spawn_agent(task_id=...)`) — ОТКРЫТА.** `Spawn` только пишет `CurrentTaskId`
  (`AgentSupervisor.cs:249-262`): нет `_kanban.Assign`, нет worktree. Компаундинг: approve такой
  задачи падает на мердже — ветка `task/<id>` никогда не создавалась (`EnsureWorktreeAsync` не
  вызывался), `MergeAgentIntoTaskAsync` → `git worktree add <path> task/T-x` → invalid reference.
- **H-4 (🟠 tasks.json) — ОТКРЫТА.** `JsonFileStore.Read` по-прежнему глотает только
  `JsonException` → null (= «файла нет»); реплея из events нет; `_taskCounter` сбрасывается;
  первая же запись перезаписывает доску. IOException в Read не ловится.
- **H-5 — ЗАКРЫТА** (retry/idle-таймаут/детекция обрыва — см. P2-5/P2-6 выше).
- **M-1 (потерянный wake) — ОТКРЫТА.** `RunUntilIdleAsync` выходит по `Busy`/`Error`/`Canceled`
  (`AgentSupervisor.cs:777-780`), в finally хода inbox не перепроверяется, после прямого хода
  (DelegateTaskTool) никто не будит. Сообщение, пришедшее во время хода, ждёт следующего
  внешнего события.
- **M-3 (`git_commit` paths строкой) — ОТКРЫТА.** `ToolArguments.GetStringArray` возвращает null
  для не-массива → `GitCommitTool` не отличает «нет параметра» от «неверный тип» → `CommitAsync(null)`
  → `git add -A` → коммит всего worktree.
- **M-4 (ветка задачи от HEAD) — ОТКРЫТА.** `GitWorkspace.cs:94` — `git branch task/<id>` без базы.
- **M-5 (watchdog) — ОТКРЫТА.** Задержка фиксированные 2с (шапка `Watchdog/Program.cs:6` обещает
  бэкофф); счётчик крашей сбрасывается после «здорового» прогона (`WatchdogLoop.cs:92-94`) —
  хост, падающий каждые ~61с, зацикливает рестарты без GiveUp; у GiveUp нет маркера/отката.
- **M-6 — ЧАСТИЧНО.** Перепроверка квоты перед exit 42 добавлена (P2-7), но drain нет:
  `Environment.Exit(42)` убивает фоновые сервисы без `StopApplication`.
- **M-7 — ЧАСТИЧНО.** ApiKey есть; UI по-прежнему без аутентификации, `AllowedHosts: *`,
  LlmPing возвращает сниппет тела в UI, правка конфигов напрямую из UI.
- **M-8 (глубина спавна) — ОТКРЫТА.** Цепочка `SpawnedBy` не проверяется.
- **M-9 — ЗАКРЫТА** (Diagnostics через Send).
- **M-10 (будить inbox после RestoreSessions) — ОТКРЫТА.** `Wake` вызывается только из `Send`
  и `EnqueueToAgent` (grep подтверждает); `RestoreSessions` inbox не будит — сообщения,
  накопленные до краха, лежат до следующего внешнего события. (Вторая половина M-10 —
  DirectorId при Kill — закрыта волной 2.)
- **M-11 (FindAgent) — ЧАСТИЧНО.** Тулзы проверяют `IsNullOrWhiteSpace`, но `RouteTerminal`
  (send_message) — нет: `to: ""` → `FindAgent("")` → `StartsWith("")` истина для всех →
  сообщение **случайному первому агенту** в порядке ConcurrentDictionary. Префиксный kill
  коротким префиксом по-прежнему может убить не того.
- **M-12 — ЧАСТИЧНО.** `SpawnOrder` добавлен, но **не персистится** (см. W3-5); выбор директора
  в `RestoreSessions` — по-прежнему по `UpdatedAt` (время последнего сохранения, не спавна).
- **M-13 (неограниченный параллелизм) — ОТКРЫТА.** `Task.Run` на каждое пробуждение без лимита.
- **M-14 — ЧАСТИЧНО.** Троттлинг стрима есть (100 мс/агент); `RaiseChanged` по-прежнему на
  каждое событие; Kanban/Dashboard перечитывают tasks.json/events.jsonl на рендер.
- **M-15 (пайпы ProcessRunner/GitService) — ОТКРЫТА.** Успешный путь ждёт `stdoutTask/stderrTask`
  без таймаута (внуки с хендлами пайпов → вечное зависание); внешняя отмена репортится как
  «Таймаут Ns» (обе реализации).
- **M-16 (watchdog смертелен при сбое запуска) — ОТКРЫТА.** `WatchdogLoop.cs:82-89` ловит только
  OCE; `Process.Start` (битый exe, access denied, гонка с prune) убивает надзирателя.
- **M-17 — ЧАСТИЧНО.** `PollStatusAsync` обёрнут; `App.xaml.cs` по-прежнему пуст (нет
  `DispatcherUnhandledException`), LogBox не ограничен.

---

## 3. Новые находки (волна 3)

Легенда: 🔴 P1 — чинить скоро; 🟡 P2 — чинить при возможности; 🟢 P3 — гигиена.
P1 среди нового не найдено — тяжёлые (C-1, H-1) уже были заявлены в v2 и остаются открытыми.

### 🟡 P2

#### W3-1. Буфер живого стрима не очищается, если ход закончился ошибкой или отменой — устаревший текст прилипает к следующему ходу
`src/Shoggoth.Host/LiveHub.cs:152-164, 189-214` + `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:657-671`

`ClearStream` вызывается **только** на `AgentDoneEvent`/`AgentErrorEvent` (LiveHub.cs:160-163).
Но ход, завершившийся исключением (LLM 5xx, `SlotWaitTimeoutException`, throw из `RouteTerminal`,
IO-сбой в `_events.Append`) или отменой (`CancelTurn`, кнопка «стоп»), **не эмитит ни одного из
этих событий**: `RunTurnAsync` лишь ставит `outcome.Error/Canceled` (строки 657-671). Буфер
`_streams[agentId]` остаётся живым:
- UI (AgentChat «⇢ сейчас» с курсором, Agents, Workspace) показывает обрывок упавшего хода
  как текущий стрим — indefinitely, до следующего хода;
- следующий ход не очищает буфер, а **дописывает в него** (`AppendStream` переиспользует
  существующий `StreamState`, строки 192-200) → в live-виде склеивается текст двух ходов.

Сценарий частый: любой сетевой сбой/400 во время генерации. Лечится: очищать стрим в
`RunTurnAsync` (finally, либо по любому исходу хода через новое событие/SessionsChanged-путь),
либо в `AppendStream` очищать буфер, если предыдущий ход закрыт без Done/Error.

#### W3-2. `finally` SlotLeaseLlmClient: исключение из `DisposeAsync` пропускает `_gate.Release()` → постоянная утечка слота
`src/Shoggoth.Core/Slots/SlotManager.cs:340-361`

```csharp
finally
{
    if (enumerator is not null)
    {
        await enumerator.DisposeAsync();   // может бросить (dispose сетевого стрима)
    }

    _gate.Release();                       // ...будет пропущено
    ...ReportSuccess/ReportFailure...      // и тоже
}
```

Если `DisposeAsync` внутренней обёртки бросит (dispose network-стрима/`HttpResponseMessage`
теоретически может — IOException при обрыве соединения), `Release` не выполняется: `_active`
в `PriorityGate` никогда не уменьшится. Каждая такая ошибка **намертво** сжимает ёмкость
endpoint'а; после MaxParallel утечек — вечный `SlotWaitTimeoutException` на всех ходах при
видимо живом сервере. Лечится тривиально: `try { DisposeAsync } finally { Release + health }`
(или Release первым). Заодно исключение DisposeAsync сейчас маскирует исходное исключение хода.

### 🟢 P3

#### W3-3. Ложный `ReportFailure` при исключении на стороне потребителя стрима
`SlotManager.cs:308-360` + `AgentSupervisor.cs:612-642`

`streamError` пишется только из `MoveNextAsync` внутреннего стрима. Если исключение возникает
**в теле** `await foreach` в `RunTurnAsync` (например, подписчик `OnAgentEvent` бросает —
`InvokeAsync` на мёртвом Blazor-циклите), освобождение стрима происходит посреди генерации:
`completed=false`, токен не отменён → `ReportFailure` на живом endpoint'е (исключение из
`MoveNextAsync` стрима здесь ни при чём — `streamError` пуст). Три таких хода →
endpoint Down → «Нет доступных LLM endpoint'ов» при полностью здоровом сервере. Триггер редок
(LiveHub защитен через InvokeAsync), но цена — обвал всей маршрутизации. Лечится: репортить
отказ только если `streamError is not null` (исключение реально из стрима), остальное — нейтрально.

#### W3-4. `delegate_task`/DryRun: Send→Wake гонится с прямым ходом; проигравший убивает агента посреди работы
`src/Shoggoth.Core/Tools/Management/ManagementTools.cs:573-588`, `src/Shoggoth.Host/Components/Pages/Diagnostics.razor:202-206`

`Send(id, task)` будит wake-цикл (`RunUntilIdleAsync` → `RunTurnAsync`), а тулза тут же зовёт
`RunTurnAsync` напрямую. Если wake-цикл успел первым (пул потоков под нагрузкой), прямой вызов
получает `Busy` → `finally` **убивает агента, который в этот момент обрабатывает делегированную
задачу** (Kill отменяет его ход): директор получает «Error: агент unexpectedly занят (гонка
спавна)», работа потеряна. В Diagnostics тот же сценарий показывает «(финального текста нет)»
при реально идущем ходе. Лечится: не слать Wake перед прямым ходом (после Send — сразу
RunTurnAsync, wake не нужен), либо при Busy дождаться завершения чужого хода и повторить.

#### W3-5. `SpawnOrder` не персистится → переизбрание директора после рестарта недетерминировано
`AgentSupervisor.cs:39, 263, 378-388`; `IAgentStore.cs` (`AgentStateRecord` — поля нет);
`RestoreSessions` (874-899 — SpawnOrder не выставляется)

Фикс M-12 добавил `SpawnOrder` для `ReelectDirector`, но в `state.json` он не пишется и при
восстановлении не читается: после рестарта у **всех** сессий `SpawnOrder == 0` → `OrderBy`
эквивалентен порядку перечисления `ConcurrentDictionary` → какой директор будет переизбран —
случайно. Лечится: поле `SpawnOrder` в `AgentStateRecord` (+ восстановление), либо
`spawnedAt`.

#### W3-6. Spawn/Kill не транзакционны с персистентностью → возможное «воскрешение» агента после рестарта
`AgentSupervisor.cs:275-285` (Spawn: `_sessions[id] = session` до `SaveState`), `321-340`
(Kill: `TryRemove` до `SaveState`)

IO-сбой при записи state (AtomicFile выжил после ретраев, но файл заблокирован — редкость,
однако возможна): Spawn — агент в памяти, но не на диске (после рестарта исчезнет); Kill —
агент удалён из памяти, но `Dead` не записан → **state.json остаётся со старым состоянием →
после рестарта убитый агент воскресает** (RestoreSessions пропускает только Dead). Лечится:
запись на диск до мутации памяти, либо откат мутации при исключении записи.

#### W3-7. Гонка Kill/Spawn за `DirectorId`
`AgentSupervisor.cs:287-290` (Spawn: `if (DirectorId is null) DirectorId = id`) vs `325-329`
(Kill: сброс + `ReelectDirector`) — обе пишут без общего лока. Интерливинг: Kill сбросил и
переизбрал X, Spawn (проверивший `is null` до сброса) перезаписывает DirectorId на себя →
переизбранный X теряет роль, «директоров» два. Окно микросекунд, но лечится тем же лока,
что и Kill.

#### W3-8. Конфиги: дубли id/имён роняют хост на старте; битый servers.json молча затирается дефолтом
`SlotManager.cs:47-52` (`ToDictionary(endpoint.Id)` — дубли в servers.json → ArgumentException →
краш старта; в отличие от `AddEndpoint`, конструктор дубликаты не проверяет);
`GitWorkspace.cs:43` (дубли имён репо с учётом регистра — тоже краш старта, уже было в v2);
`Program.cs:53-59` — **битый** servers.json → `Load` возвращает [] → `Count == 0` → создаётся
дефолтный endpoint и **перезаписывает файл конфига пользователя** (та же семья потери данных,
что H-4 для tasks.json). Лечится: дедупликация/карантин в конструкторах и загрузчиках;
различать «файла нет» и «файл битый» (второе — не перезаписывать).

#### W3-9. Кэш `llmClients` никогда не чистится
`Program.cs:88-93` — каждая правка BaseUrl в Settings добавляет в `ConcurrentDictionary`
новый `OpenAiLlmClient` (со своим HttpClient); старые остаются на всю жизнь процесса.
Медленно, но с утечкой при частых правках endpoint'ов. Лечится: удалять запись при `RemoveEndpoint`/
смене URL (или не кэшировать RetryingLlmClient-обёртку, а чистить по endpoint'ам).

#### W3-10. `Builds.razor Refresh()` — IO без catch (аналог починенного P3-18, но на стороне хоста)
`Builds.razor:64-70` — `VersionPointer.Read`/`BuildJournal.Read` в `OnInitialized` без обёртки:
заблокированный/битый `current.txt` → необработанное исключение в `OnInitialized` → падение
цирквита страницы. Лаунчер-side починен (P3-18), хост-side — нет. (BuildJournal.Read ловит
JsonException, но не IOException.)

#### W3-11. MainLayout: индексы вопросов человеку съезжают после переполнения капа
`MainLayout.razor:45-53` (индекс захватывается при рендере) + `LiveHub.cs:104-107`
(`_attention.RemoveAt(0)` при > 20) — удаление с начала сдвигает все индексы: ✕ у старого
рендера dismiss-ит **не тот** вопрос. Редко (нужно 20+ неотклонённых вопросов), но лечится
id-шником вместо индекса.

#### W3-12. API: FindAgent→действие без защиты от гонки (семья починенного P2-8)
`Api.cs:75-96` (`/assign`: агент мог быть убит между `FindAgent` и `AssignTask` → `Send`
бросает → **500**) и `Api.cs:175-193` (`/messages`: то же в `Send`). Review-путь починен
(IsAgentAlive + catch), assign/messages — нет. Лечится тем же паттерном.

#### W3-13. Снапшот самосборки копирует runtime-данные агентов (`src/Shoggoth.Host/data/`)
`SnapshotCopier.cs:23-26, 55-79` — фикс P3-20 сделал исключения `config/data/run` **только
верхнеуровневыми**; вложенный `src/Shoggoth.Host/data/` (состояния агентов, история разговоров,
inbox — каталог реально существует и непуст) теперь попадает в `run/snapshots/<version>/`.
Итог: снапшоты раздуты и содержат содержимое переписки агентов; восстановление из снапшота
принесёт stale-runtime-данные. Лечится: исключать `data` на любой глубине внутри `src/`
(или вынести runtime-данные из src — P3-27 волны 1).

#### W3-14. `report_done` на уже Done-задаче — жёсткий отказ хода вместо мягкого
`AgentSupervisor.cs:991-994` → `KanbanService.Move` бросает (`Done → Review` недопустим,
`KanbanService.cs:83-88`) → исключение в теле event-петли → ход падает с `LastError`
«Недопустимый переход…». Сценарий: задачу закрыли, пока агент работал, агент отчитался.
Разговор при этом well-formed (терминал + заглушки), но ход помечен ошибкой без причины для
агента. Лечится: проверять статус до Move (Done → пропустить с событием/заметкой в отчёт).

#### W3-15. Мелочь гигиеной (одной строкой)
- `ReviewService.TrialMergeAsync`: каталоги `_trial/<taskId>` не удаляются (только worktree) —
  пустые директории копятся (ReviewService.cs:327-332).
- `TaskDetails.Assign()` — fire-and-forget (известно из v2): исключения ненаблюдаемы,
  «Задача назначена» показывается до завершения git-операций. Любопытный факт: **компилятор
  здесь не даёт CS4014** (проверено: в чистом C# предупреждение есть, в Razor-сгенерированном
  коде — нет), поэтому «0 предупреждений» его не выдаёт.
- `PriorityGate.AcquireAsync` fast-path игнорирует уже отменённый токен (известно из v2,
  безвредно: аренда возвращается нейтрально).
- `FileEventLog`: после ротации UI-страницы (Events/Search/Dashboard) видят только текущий
  файл — архивы для поиска недоступны (осознанный трейдфейк ротации, но стоит знать).

---

## 4. Что хорошо (подтверждено этой волной)

- **Фикс-свип волны 2 сделан аккуратно**: каждый фикс снабжён комментарием со ссылкой на
  находку, ключевые закрыты регрессионными тестами (19 новых, все зелёные).
- **ConversationGate/ConversationSnapshot** — правильный паттерн (единый лок мутаций и
  снимков), порядок локов документирован (InboxGate → ConversationGate), циклов нет.
- **Llm-стек стал зрелым**: типизированные исключения со статус-классами, retry только
  connection-level до первого чанка, overflow-retry строго один, idle-таймаут, детекция
  обрыва — DESIGN §5.1/§16.1 наконец выполнен.
- **Kill/ход**: флаг Killed + CTS-регистрация + ожидание остановки хода — гонки закрыты.
- **Тестовая культура**: ScriptedLlmClient/стабы (Flaky/Blocking/Batch) покрывают даже
  нетривиальные сценарии (overflow, дубль-start, mid-batch terminal).

## 5. Топ рекомендаций (порядок работ)

1. **C-1** (из v2, открыта) — общий `data/config` от repoRoot: без этого самосборка и
   рестарты теряют состояние, а prune его уничтожает. Самая дешёвая и самая важная правка.
2. **W3-1** (прилипчивый стрим-буфер) — 20 минут: очищать буфер при любом исходе хода.
   Виден пользователю при каждом сетевом сбое.
3. **W3-2** (утечка слота при DisposeAsync) — 10 минут: try/finally вокруг Release.
4. **H-1** (из v2, открыта) — принудительная ToolPolicy в точке исполнения (иначе все
   DeniedTools-гарды декоративны).
5. **W3-4 + M-1** (потерянные wake/убийство во время хода) — один заход по
   DelegateTaskTool/RunUntilIdleAsync: не терять сообщения и не убивать живого агента.

---

*Метод: личное чтение ~95% кодовой базы (без субагентов), сверка с тремя предыдущими
отчётами, проверка фикс-свипа 11:13–11:54 по коду и тестам, проверка C-1 по фактической
раскладке `run/` на диске, сборка (0/0) и тесты (235/235).*
