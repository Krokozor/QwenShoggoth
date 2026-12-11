# CHAT SLOTS — слоты сервера на чат (пиннинг + видимость)

> Статус: **реализовано** (2026-12-10). Решения владельца: мягкий пиннинг + фолбэк
> (модель аренды §5.2 не ломается); скоуп — пиннинг + видимость (волны 1–3);
> управление — в трёх местах: /workspace, /agents, тулбар чата.
> Проверка: build 0 errors; тесты 495 (Core 456 + Host 39): +10 ChatSlotsTests
> (пиннинг/персист/фолбэК/анти-спам) +7 SlotUsageTrackerTests (юнит + интеграция
> через SlotManager: аренда видна во время стрима, снимается после и при ошибке).
> Живой smoke: /agents, /workspace, /dashboard, чат — селекторы и бейджи на месте.

## Проблема

«Слот сервера» сейчас — анонимная аренда: дашборд показывает «занято 3/8»,
но **не видно, какой чат что жрёт**. Пер-чат пиннинг сервера заложен в модель
(`Agent.ServerId`, персист в `state.json`, восстановление при рестарте),
но **мёртв**: `Spawn()` не принимает serverId, тулзы `set_server` нет,
UI не ставит — работает только профильный `AgentProfile.ServerId` (Настройки).
Фолбэк на другой endpoint при падении пиннутого — тихий: ни события, ни сигнала в UI.

Основание в доках: DESIGN.md §16.7 «слот-пиннинг на сессию (SessionData.SlotId)»
(идея QP), steal-list «Слот KV-кеша сессии» (селектор + валидация + гвард
занятости), §16.2 `SlotUsageTracker` («кто какой слот занимал») — помечено
«берём», не реализовано.

**Нюанс стека**: у нас `v1/chat/completions`, сервер сам управляет KV/слотами
(DESIGN.md §16 «что не спиздить»). Буквальный llama.cpp `slot_id` не переносится:
наш «слот» = аренда в `PriorityGate`. Пер-чат «слот» = (а) какой endpoint,
(б) видимость «кто сейчас держит аренду».

## Волна 1 — ядро: оживить пер-чат пиннинг

- `AgentSupervisor.SetServerPin(AgentId id, string? serverId)` — по образцу
  `SetSlotPriority` (`AgentSupervisor.cs:1262`): валидация «endpoint есть в
  `SlotManager.Endpoints`» (или `null` = авто), `session.Agent.ServerId = …`,
  write-through `SaveState(ToRecord(session))` (поле в рекорде уже есть),
  `SessionsChanged` + домен-событие `agent.server_pinned` {agent, serverId}.
- `Spawn(…, string? serverId = null)` — опциональный параметр в конец сигнатуры
  (вызовы: тулзы spawn_agent/delegate_task, бутстрап — не ломаются).
- `AgentSession.LastServerId` (string?) — endpoint, реально использованный
  последним ходом; ставится в `ResolveLlm` (`AgentSupervisor.cs:1248`).
- **Честный фолбэк без трогания SlotManager**: `ResolveLlm` знает pinned и
  фактический endpoint — если `pinned is not null && endpoint.Id != pinned`,
  домен-событие `slot.fallback` {agent, pinned, actual}. Анти-спам: событие
  только при смене `LastServerId` (иначе — каждый ход при лежащем сервере).
- Приоритет разрешения не меняется: `Agent.ServerId ?? Profile.ServerId ?? авто`.

## Волна 2 — UI в меню чатов (три места, одно состояние)

- **/workspace** (`Workspace.razor`): в хедере ноды — `<select>` «сервер»:
  «— (авто)» + id endpoint'ов; `@onchange` → `SetServerPin`. Бейдж состояния
  endpoint'а (Up/Down, цвет как на дашборде); если `LastServerId` ≠
  эффективного пиннинга — предупреждающий бейдж «фолбэк: {id}».
  Тултип в духе QP (steal-list §1.1): «Сервер для ходов этого чата: — =
  сервер выбирает сам (по приоритету); пиннутый сервер лёг — ходы уходят на
  доступный с предупреждением».
  Заметка: `workspace.js:131` pointerdown уже игнорирует `select` —
  Blazor-события внутри нод работают, drag не мешает.
- **/agents** (`Agents.razor`): такой же селектор рядом с полем приоритета
  слотов (`Agents.razor:62`); в форму спавна — селектор сервера
  (параметр `Spawn`).
- **AgentChat.razor**: в тулбаре — селектор «сервер» + бейдж фолбэка.
- Все три места читают одно состояние (`Agent.ServerId` + `LastServerId`),
  `SessionsChanged` уже рассылается — рендер без новых механизмов.
- `@inject SlotManager Slots` в Workspace.razor и Agents.razor (для списка
  endpoint'ов и их состояний).

## Волна 3 — видимость: SlotUsageTracker (§16.2)

- `Core/Slots/SlotUsageTracker.cs`: потокобезопасный учёт аренд
  (`Acquire(agentId, serverId)` / `Release(agentId, serverId)` / `List()`).
- Шов: `SlotManager.Resolve/ResolveWithEndpoint` получают опциональный
  `string? agentId = null`; `SlotLeaseLlmClient` — Acquire после успешной
  аренды в `PriorityGate`, Release в том же finally, где `_gate.Release()`
  (`SlotManager.cs:403`). `AgentSupervisor.ResolveLlm` передаёт
  `session.Agent.Id.Value`.
- **/dashboard**: в таблицу «Серверные слоты» — колонка «Занято»: имена
  агентов-держателей + время аренды (join agentId → имя через
  `Supervisor.Sessions`). Ответ на «какой чат какой слот расходуется».
- Очередь ожидания (кто стоит) — НЕ делаем: `PriorityGate.Waiter` анонимен;
  identity-waiter'ы — отдельная фича (бэклог).

## Тесты

- Core (`AgentSupervisorTests`, `AgentSupervisorPersistenceTests`,
  `SlotManagerTests`, `SlotPrioritizationTests`):
  - SetServerPin: персист → восстановление после рестарта; неизвестный id →
    отказ; null = авто; событие `agent.server_pinned`.
  - Spawn(serverId): пиннинг доезжает до первого хода.
  - Фолбэк: пиннутый endpoint Down → ход уходит на доступный, событие
    `slot.fallback`, `LastServerId` выставлен; повторные ходы при том же
    фолбэке — без спа событий.
  - SlotUsageTracker: acquire/release, несколько endpoint'ов, конкурентные
    аренды; Release после ошибки стрима не теряет аренду ( finally-путь).
- Host: новых UI-тестов не нужно (конвенция: LiveHub/ToolCallText/AgentMarkdown);
  живой smoke — селекторы на трёх страницах, дашборд с держателями.

## Осознанно НЕ делаем (бэклог)

- Жёсткая привязка / квоты слотов на чат — конфликт с моделью аренды §5.2
  (решение владельца 2026-12-10: слоты перемещаются между агентами).
- Тулза `set_server` для директора — после того как UI-путь заработает.
- llama.cpp `slot_id` per-чат — сервер-специфичное расширение клиента;
  урок §16.2: «валидировать capabilities до того, как полагаться»
  (битый id_slot сервер молча ремапит в слот 0).
- Identity waiters в PriorityGate (кто в очереди).

## Документация после реализации

- DESIGN.md §5.2: пер-чат пиннинг жив (SetServerPin + UI), события фолбэка,
  SlotUsageTracker.
- DESIGN.md §16.2: SlotUsageTracker — «реализовано».
- Steal-list §6: статус-волна.

## Волна 4 (2026-12-11): горячая смена сервера + занятость слотов в AUTO

Фидбэк владельца: (1) переключение сервера в чате во время генерации требовало
ручной остановки/продолжения хода; (2) авто-агенты сидят в очереди насыщенного
приоритетного сервера, хотя на другом endpoint'е слоты свободны.

- **Горячая смена посредине хода**: клиент хода — `MigratingTurnClient`
  (Core/Slots): перед каждым шагом генерации перечитывает пиннинг; пиннинг уехал
  — старая аренда слота освобождается, берётся новая (SLOT_LIFETIME), модель/
  зрение/подписи сообщений хода следуют за endpoint'ом (AgentLoopRequest
  Model/ServerId/AllowImages стали set). Идущий стрим не прерывается — смена
  действует со следующего шага. AUTO посредине хода не мигрирует.
- **Тёплая аренда** (`AcquireOrReuseTurnLease`): переиспользуется только если
  пиннинг не уехал с её endpoint'а (лёгший пиннутый сервер — сверка с
  результатом разрешения пиннинга).
- **AUTO учитывает занятость слотов** (`SlotManager.ResolveEndpoint`): среди
  доступных endpoint'ов предпочтительны те, у которых есть свободная ёмкость
  шлюза (Active < Capacity), по приоритету; пиннинг — жёсткое предпочтение
  (очередь на пиннутом); все насыщены — очередь у приоритетного (прежнее поведение).
- Тесты: `HotServerSwitchTests` (миграция посредине хода, освобождение старой
  аренды до стрима, фолбэк+событие при лёгкой цели, тёплая аренда при смене/
  без смены пиннинга, AUTO при насыщенном приоритетном и при свободных обоих).

## Фикс (2026-12-11): компакция на слоте хода

Аудит после WORKSPACE_V2: компакция после хода (и overflow-retry) шла
ОТДЕЛЬНЫМ клиентом — на сервере с MaxParallel=1 она вставала в очередь за
слотом хода, который освобождался только после её завершения (дедлок до
SlotWaitTimeout, компакция тихо падала в Failed — слои не записывались).
Исправление — QP-паттерн §16.2 («сервисные вызовы идут на слоте
суммаризируемой сессии»): `AgentCompactionCoordinator.MaybeCompactAsync/
ForceCompactAsync` получают клиент хода (`MigratingTurnClient` — аренда
SLOT_LIFETIME к этому моменту ещё не освобождена, finally хода позже);
ручная компакция («Сжать контекст») переиспользует тёплую аренду
(`HeldSlotLease.Client`), если она есть. Резолв в `SummarizeAsync`
остался (нужно имя модели endpoint'а) — обёртка слота аренды при создании
не потребляет, поэтому лишний клиент безвреден.

Побочно (та же сессия аудита): `ContextCompactor.EstimateTokens` больше не
считает `Reasoning` — `OpenAiLlmClient.BuildMessage` его в запрос не
включает, учёт размышлений завышал оценку и триггерил компакцию раньше
срока. Тесты: `Compaction_MaxParallelOne_UsesTurnSlot_NoDeadlock`
(регресс дедлока: без фикса падает по таймауту аренды),
`EstimateTokens_IgnoresReasoning_NotSentToServer`.
