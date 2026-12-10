# Дайджест `refactoring.md`

Источник: `V:\QwenPlayground\refactoring.md`. Объём исходника — **1428 строк / ~240 КБ**.  
Ниже собраны **инциденты и баги**, **решения владельца**, **явные правила «больше не делаем X» / «всегда делаем Y»**. Конкретные имена файлов, классов, команд, настроек, числа и даты сохранены.  
Обозначения:

- **Дата** — дата записи/фикса в журнале; если дата обнаружения не указана, это сказано явно.
- **Открыто** — в журнале нет записи о фиксе; часто есть только предложенное лечение.
- Обычные рефакторинги без бага в раздел «Инциденты» не включались; важные архитектурные решения собраны отдельно.

---

## 0. Базовые принципы, заданные владельцем

Из секции «Принципы (заданы владельцем проекта)», `refactoring.md:5-9`:

1. **Расширяемость > микрооптимизации.** Не разменивать гибкость архитектуры на экономию тактов.
2. **Класс = файл.** Если класс просит собственный файл или разделение — не лениться.
3. **Комментировать несамоочевидное.** Шапка файла или комментарии в функциях. Мысли о развитии проекта сохранять в `refactoring.md` или в коде.

Владелец отдельно отклонил **partial-классы**: это не инкапсуляция, а нарезка на удобочитаемые куски. Критерий — **модуль с ограниченным наружу API, непрозрачными внутренностями**; каждый шаг — отдельный модуль + сборка + тесты + коммит. (2026-09-17 (48))

---

## 1. Инциденты и баги

### 1.1. Субагенты / оркестрация

> В текущем журнале подсистема субагентов называется **Orchestration / Orchestrator**. Отдельные записи про «внешние» субагенты вроде OpenCode встречаются как факт процесса, но не как runtime-баги QwenPlayground. **Оркестратор в итоге удалён целиком.**

#### Orchestrator не потокобезопасен — **fixed**, 2026-08-05

- **Источник:** `Orchestration/Orchestrator.cs:114,198`; найденные проблемы #1; changelog 2026-08-05 «первая волна».
- **Симптом:** `Post` с UI-потока модифицировал `_room` / `_agents` во время итерации pump-потока; возможны гонки, мутация коллекций во время перечисления, рассинхрон состояния.
- **Причина:** общий chat-room / agents state читался и писался из UI-потока и pump-потока без единого gate-lock; передача происходила по живым спискам.
- **Фикс:** введён gate-lock; вместо итерации по живым спискам берутся снимки; `Post` и pump работают через сериализованный доступ. Тесты `OrchestratorTests`. Позже весь Orchestration удалён.
- **Связанный фикс:** персистентность вынесена в `Orchestration/OrchestratorStore.cs`, debounce-запись **400 мс**, `Flush()` при закрытии окна (`MainWindow.Closing` → `MainViewModel` → `OrchestratorViewModel`); комната обрезается до **1000** сообщений (`ChatRoom.TrimStart` + сдвиг `RoomPosition`). 2026-08-05. Позже удалено вместе с оркестратором.

#### `Spawn(name, prompt, task)` игнорировал `task` — **fixed**, 2026-08-05

- **Источник:** `Orchestration/Orchestrator.cs:98`; проблема #2.
- **Симптом:** задача субагента терялась; `Spawn` принимал `task`, но не использовал его; в `EnsureDirector` задача не доезжала.
- **Причина:** мёртвый параметр / неверный путь доставки задачи.
- **Фикс:** параметр `task` убран; доставка задач — только через `Post`. Позже весь Orchestrator удалён.

#### Pump глохнет при остатке очереди — **fixed**, 2026-08-05

- **Источник:** `Orchestration/Orchestrator.cs:174`; проблема #3.
- **Симптом:** если очередь не опустела за `MaxTurnsPerPump`, pump переставал дальше обрабатывать сообщения.
- **Причина:** за один запуск pump обрабатывался только лимит ходов; при остатке новый запуск не запускался.
- **Фикс:** перезапуск pump, пока очередь не пуста / при остатке очереди. Позже весь Orchestrator удалён.

#### История субагентов неограниченно растёт — **fixed**, затем подсистема удалена

- **Источник:** найденные проблемы D; changelog 2026-08-18 «Оркестратор-компакция»; 2026-08-21.
- **Симптом:** история агента в оркестраторе росла; персистентность и контекст могли вытеснять полезное.
- **Причина:** нет ротации / сжатия истории; system-промпт агента и рабочая история живут в одном контексте.
- **Фикс:** `ContextMaintenance` / `CompactAgentHistoryAsync` (`Core/Orchestration`); если история **>70%** окна, перед генерацией сжимать через `ContextCompactor`, `keepRatio = 0.4`; условие по `contextWindow` (4-й параметр `Configure`); system-промпт сохраняется, к нему добавляется `SummaryMarker`; best-effort, ошибка компакции не роняет ход. Затем **весь оркестратор удалён**.
- **Предыдущий фикс порога:** порог компакции при истории **>70%** окна, `ContextCompactor`, keep ratio **0.4**; компакция ветки `ReplaceAll`, main `TruncateKeep`.

#### Отдельные лимиты субагентов — **fixed**, 2026-08-21

- **Источник:** changelog (20) `OrchestratorTests`; changelog «Лимиты агентного цикла»; 2026-08-21.
- **Симптом:** общий лимит цикла main-агента смешивался с лимитом субагентов.
- **Причина:** `maxIterations` main и отдельный лимит под-агентов задавались в одном месте / не разделялись.
- **Фикс:** `AppSettings.MaxIterations` (default **50**, `0` = без лимита) для main; `SanityCheckInterval` (default **20**, `0` = off); оркестраторские под-агенты оставлены с **`maxIterations: 6`**, явно не тронуты; тогда оркестратор позже удалён.

#### Отдельные профили / маршруты для субагентов — **partial foundation**, 2026-08-25

- **Источник:** changelog (32) `AgentRuntime`, `AgentLoopRequest`, `ToolContext`; 2026-08-25.
- **Симптом / цель:** дочерние агенты не могли иметь изолированный профиль, очередь вопросов, маршрут interactive/confirm; всё было привязано к глобальному Main.
- **Причина:** жёсткое чтение `AppSettings.Get()`, глобальная `AgentInteraction`, `ToolContext` без scope/runtime.
- **Фикс:** `Core/Runtime/AgentRuntime.cs`, `AgentRuntime.Main`, `AgentLoopRequest.Runtime`, `ToolContext.Runtime`, `ToolContext.Scope`, `AgentInteraction` facade; `AgentRuntime` получает `Func<AppSettings>` и `Ask` / `Confirm` + `TryAsk` / `TryConfirm`; `ask_user` и shell-confirm читают `context.Scope.TryX`; изолированный агент получает свой маршрут даже при зарегистрированном Main. Поведение не менялось; тесты `AgentRuntimeTests` (+9), итого **279/279**. Но `ask_user` как пользовательская фича позже удалена.

#### Инцидент параллельной правки MainViewModel / аудит — **fixed / audited**, 2026-08-22

- **Источник:** changelog (5) 2026-08-22; changelog (30) 2026-08-22.
- **Симптом:** после параллельного рефакторинга резидентным и внешним агентом нужно проверить, не осталось ли мёртвого кода, несогласованных FSM-переходов, проблем компакции/бэкапа/слоистого конвейера.
- **Причина:** два агента правили `MainViewModel` параллельно; отдельно был уничтожен `MainViewModel.cs` ошибочной PowerShell-командой.
- **Фикс:** аудит; удаление мёртвого кода; исправлен устаревший doc-comment `GenerateCoreAsync`; тесты `SystemPromptInjectionTests` (+4); `MainViewModel` восстановление см. §1.5. Главный инцидент с уничтожением файла относится к сессионному / файловому разделу.

---

### 1.2. Слоты / KV-кеш, prompt-cache, точный подсчёт контекста

> **Отдельных записей в исходнике про llama.cpp `slot_id`, `n_keep`, `n_slots`, per-slot KV eviction, `cache_prompt`, slot shift/restore не найдено.** Ниже выделены все зафиксированные инциденты KV-кеша / prompt-cache / token budget. Важно различать **KV-кеш модели** и собственные mtime-кеши приложения.

#### Локальный BPE tokenizer расходился с сервером → локальный подсчёт блокировал контекст — **fixed**, 2026-08-20

- **Источник:** changelog 2026-08-20 `BPETokenizer`; `Core/Tokenizers/BPETokenizer`, `Core/Tokenizers/TokenCounter`, `assets/tokenizer.json`.
- **Симптом:** локально посчитанный размер промпта говорил «влезает», а сервер отвечал **400**; локальное число могло отличаться от серверного токенизатора на **сотни токенов**.
- **Причина:** аппроксимация BPE tokenizer не совпадала с фактическим токенизатором llama.cpp; локальная оценка `chars/4` была отклонена владельцем. Раньше 2026-08-18 локальный BPE был добавлен, но 2026-08-20 выведен из активного пути.
- **Фикс:** **только фактический счёт сервера**: `usage.tokens_evaluated` / `tokens_evaluated`, затем точный `/tokenize`, `api/extra/tokencount`; иначе `null` / `InvalidOperationException`, UI `?`, **неизвестно ≠ число**; локальный BPE и `chars/4` удалены из активного пути; `BPETokenizer` + `TokenCounter` сохранены как **WIP / долгосрочный проект**. `PromptTokens` — `int?`. `CountNextPromptTokensAsync` требует точное число; `CountRenderedPromptTokens` удалён. `TokenCounterTests` удалены. **Final backlog:** вернуть BPE только после early-merge ByteLevel, NFC, special tokens и сверки с `/tokenize ≈ 0`.
- **Принцип владельца:** «мы всегда должны знать фактический размер»; `chars/4` отклонено; количество токенов **ТОЛЬКО фактический счёт сервера, никаких оценок**.

#### `ContextOverflowException`: сервер ответил 400 «exceeds the available context» — **fixed + retry**, 2026-10-13/14

- **Источник:** changelog 2026-10-13/14, п.9 «Бюджет картинок, два слоя»; `Core/Agent/TurnPipeline`, `ContextMaintenance.ForceCompactAsync`.
- **Симптом:** ход падает HTTP 400 с сигнатурой **`exceeds the available context`**; в контексте мало места, особенно с картинками.
- **Причина:** фактический промпт + media/image reserve + output reserve превышает доступный `n_ctx`; llama.cpp не экспозирует `--image-min/max-tokens` (проверено `/props` и extra-API).
- **Фикс:** `ContextOverflowException`; при 400 определять сигнатуру; `ContextMaintenance.ForceCompactAsync`; **ровно 1 retry**, только если `iterations == 0`. Дополнительный бюджет картинок двух слоёв:
  - `AppSettings.ImageTokensMax`, default **512**; `PromptPipeline.CountNextTokensAsync` добавляет `(количество маркеров в следующем промпте) × ImageTokensMax` к серверному `/tokenize`;
  - server `/props` `media_marker`, `n_ctx`, `default_generation_settings`; `ServerProps`; 400-сигнатура — второй слой.
- **Открыто:** живой тест слоя `ContextOverflowException` — владельцем, с мелким контекстом сервера.

#### Смена «полок» меняет системный промпт / tool list → KV rebuild — **fixed / tracked**, 2026-09-02 → 2026-09-17

- **Источник:** changelog (D) 2026-09-02; `ShelfState`; `SystemPromptAssembler`; `[shelf-cache]`.
- **Симптом:** activate/deactivate shelf меняет промпт и доступные tools; KV-кеш ребилдится; ответы shelf-тулов раньше не показывали, что изменилось в промпте; пользовательское меню и превью могли расходиться.
- **Причина:** динамический `ToolGroupIndex`, per-session active shelves, conditional tools, prompt rebuild; staged deactivation и частые переключения.
- **Фикс:**
  - `activate_shelf` / `deactivate_shelf`, per-session `sessions/<id>/shelves.json`;
  - immediate activation; **staged-деактивация через pending**; `ShelfState.Activate` / `Deactivate`, `ShelfResult.Activated/AlreadyActive/Reactivated/Deactivated/NotActive`;
  - pending отменяется повторной активацией; flush pending при первом запросе после рестарта; `DeactivateUnusedShelves(conversation)` после компакции; **batching staged-деактиваций**;
  - единый `SystemPromptAssembler`: `ResolveSystemPrompt`, `ToolsFor(allowed)`, `EffectiveShelves`, `DeactivateUnusedShelves`; **KV-rebuild detection**; cache; «превью и ход совпадают по построению»;
  - реальный запрос и превью используют **Core + active shelves**, `PromptPipeline.AdvertisedTools`, `ShelfFilteredTools`, `activeShelves`;
  - KV-кеш ребилд трекер **`[shelf-cache]`**; неактивные полки экономят **~2k токенов**; Core всегда, Browser/CSharp по требованию.
- **Тесты:** `ShelfStateTests`, `SystemPromptAssembler`, builds **20260902-072236**, **20260916-200338**, **20260917-091355**; ручная проверка UI on→pending→on, counter, per-session persist, restart.

#### Системный промпт пересобирался слишком часто / кеш не использовался — **fixed**, 2026-08-22

- **Источник:** changelog (9); `FileDependentCache<T>`; `InjectedIdentity`; `ProjectNotebookStore`; `MemorySurfacer`.
- **Симптом:** на каждой итерации хода перечитывались `main-agent.md`, `layers.json`, `trajectory.md`; `journal.json` читался на каждом state-блоке и рос безгранично; `FileDependentCache` в одной версии перевычислялся каждый вызов.
- **Причина:**
  - системный промпт пересобирался без кеша;
  - `FileDependentCache` при первом `Get` не выполнял цикл сравнения → снапшот получал defaults → cache invalidated каждый раз; **perf-регрессия хот-пути рендера вместо оптимизации**;
  - mtime / existence snapshot не совпадал.
- **Фикс:** `FileDependentCache<T>`, кэш по **mtime + existence**; **пересборка только при изменении mtime/существования**; правка агентом через `edit_file`, `AtomicFile` rename и `AtomicFile.WriteAllText` инвалидирует; **снапшот считается всегда**; `FileDependentCache` также используется для `external/README.md`, `ProjectNotebookStore`, `InjectedIdentity`, `GetLastBuildEntry`. `ProjectNotebookStore` инжектит **хвост** записной книжки от последнего `## Backlog`, cap **2000 символов**.
- **Тесты:** `FileDependentCache` (5), render regression; итого **184/184** etc.

#### `FileDependentCache` snapshot bug — **fixed**, 2026-08-22 (10)

- **Источник:** changelog (10); tests caught real bug in `FileDependentCache`.
- **Симптом:** при первом `Get` кеш перевычислялся на **каждом** вызове; в snapshot писались defaults.
- **Причина:** comparison loop не выполнялся; snapshot не был посчитан.
- **Фикс:** всегда считать snapshot. Сборка `tests/QwenPlayground.App.Tests`, **28 тестов**, итого **212/212**; позже `FileDependentCache` вынесен в Core/Serialization.

#### `PromptTemplateSet.Render`: `{{key}}` внутри значения подставлялся повторно — **fixed**, 2026-08-22

- **Источник:** changelog (7); `Core/Templates`.
- **Симптом:** последовательный `Replace` подставлял `{{key}}`, встретившийся **внутри уже подставленного значения**, содержимым другого аргумента; transcript модельно-управляемый.
- **Причина:** replacement pipeline был многопроходным; внедрённый `{{...}}` позже сканировался заново.
- **Фикс:** однопроходная замена плейсхолдеров.

#### `QwenChatTemplate.AppendAssistant` мутирует render-input; `StateBlock.MsgId` заражается — **open finding**, 2026-09-04

- **Источник:** 2026-09-04 аудит, п.5; `QwenChatTemplate.AppendAssistant`, стр. 236.
- **Симптом:** render меняет вход; `message.StateBlock.MsgId = message.Id`; если `StateBlock` общий для нескольких сообщений — перекрёстное заражение.
- **Причина:** render не чистый; mutation hidden side effect.
- **Фикс:** в журнале только **лечение**: сделать render чистым; **не зафиксировано как применённый фикс**. В более поздних записях `AppendAssistant` получает `MsgId`, но исходная находка остаётся в журнале.

#### `StateBlock` rendering invariants — **fixed**, 2026-08-22

- **Источник:** changelog (8); `Core/MetaInfo/StateBlock`.
- **Симптом:** render мог создавать поля, которые собственный `Parse` не читает.
- **Причина:** полу-null `context=/32768`; `mem` без `Id` / `Relevance`; многострочные текстовые поля; локальная культура времени.
- **Фикс:**
  - `context=/32768` (полу-null) не пишется;
  - `mem` без `Id` / `Relevance` пропускается;
  - переносы в текстовых полях сплющиваются; парсер режет блок по строкам;
  - `time=` рендерится в invariant culture, иначе `Parse` не читает `time=`;
  - `StateBlock` — единый владелец `Build` / `WithField` / `Parse` / `SplitLeading`, позже `WithNag`, `WithHeartbeat`, `SplitLeading`;
  - `StateBlock.WithNag` **сознательно мутирует** блок; контракт закреплён тестом `WithNag_MutatesExistingBlock`; **решение НЕ-фикса**, единственный вызов передаёт свежий блок. **Решение НЕ-фикса** датировано 2026-08-22.

#### Literal template tokens in answer / `tool_call` ломают парсинг — **known hazard + workarounds**, 2026-08-16 → 2026-08-17

- **Источник:** `refactoring.md` «Опасность саморедакции»; `Sandbox/patch_template_meta.py`, `Sandbox/patch_agentloop_meta.py`, `Sandbox/compile.py`, `Sandbox/decompile.py`.
- **Симптом:** литеральные системные токены шаблона нельзя писать в видимый ответ и аргументы `tool_call`; парсер чата обрежет сообщение/аргументы.
- **Причина:** Qwen chat-template / output parser используют служебные токены; агент правящий шаблон может встретить запрет.
- **Фикс / workarounds:** `\x3c` / `\x3e` escaping в C#; marker-based python patches; virtual markup `Sandbox/compile.py` / `Sandbox/decompile.py`; one-shot sandbox patches; не писать литералы в output/tool args.

#### `ServerProps`: `/props`, `media_marker`, `n_ctx`, `GET /props`, TTL / negative caching — **fixed**, 2026-08-21 → 2026-08-22

- **Источник:** `Core/Inference/ServerProps`; `MultimodalContext`; `BuildMultimodalContextAsync`.
- **Симптом:** серверные факты запрашивались повторно; `http.GetStringAsync(...).GetAwaiter().GetResult()` блокировал UI до **5 с**; `GET /props` на каждый render; текстовый сервер без `media_marker` опрашивался лишне; sync fallback.
- **Причина:** разрозненные `_mediaMarker`, `_serverNContext`, `_serverNContextFetchedAt`; sync-over-async; нет negative cache; per-call `HttpClient`.
- **Фикс:** `ServerProps.FetchAsync`; **общий static HttpClient**; `GET /props` cache **TTL 30 с**; `media_marker`; `n_ctx` top-level or `default_generation_settings`; `LastPromptTokens`; `LastActualPromptTokens(conversation)`; **successful responses cached on TTL even without media_marker; errors are not cached**; `SetMediaMarker` удалён; `BuildMultimodalContextAsync(ct)`; `RenderNextPromptAsync(ct)`. Date 2026-08-22.

#### `ContextMaintenance` `_surfacer.Clear()` дважды — **open finding**, 2026-09-04

- **Источник:** 2026-09-04 audit п.15.
- **Симптом:** лишний повторный clear; потенциально сбрасывается surfaced-пул.
- **Причина:** `_surfacer.Clear()` вызывается в `RunAsync` + `CompactLayersAsync`.
- **Фикс:** **не зафиксирован**.

#### `MemorySimilarity.ScanPassAsync` O(n³) — **open finding**, 2026-09-04

- **Источник:** 2026-09-04 audit п.16.
- **Симптом:** на всех парах `pairs.Pending.Any(...)` O(n) внутри двойного цикла → **O(n³)**.
- **Причина:** linear search inside nested loops.
- **Фикс:** **не зафиксирован**; лечение — индексируемые множества при росте памяти; «пока память мала не болит».

#### `TokenCounter` / `BPETokenizer` known defects — **open / WIP**, 2026-09-04 → 2026-08-20

- **Источник:** 2026-09-04 audit п.8-9; backlog BPETokenizer; `Core/Tokenizers`.
- **Симптомы:**
  - `TokenCounter` — мёртвый код, нигде не вызывается, но загружает `BPETokenizer`; предложение удалить или пометить WIP.
  - `BPETokenizer.EncodeWord`: неизвестный merge молча добавляет **token ID 0 (BOS)**; опасный тихий fallback даже для WIP-кода.
- **Причина:** неполный BPE merge pipeline; no active path, но код сохранён.
- **Фикс:** BPE выведен из боя; `TokenCounterTests` удалены; **полный мердж-проход / исправление ID 0 не зафиксированы**; backlog требует early-merge ByteLevel + NFC + special tokens + live check `/tokenize`.
- **Дата:** обнаружено 2026-09-04; BPE removed from active path 2026-08-20.

---

### 1.3. Компакция

#### Индентация `MainViewModel.CompactAsync` сломана — **fixed**, 2026-08-16

- **Источник:** «Мелочи»; `MainViewModel.CompactAsync` ~:603.
- **Симптом:** индентация сломана.
- **Причина:** ночная переработка `CompactAsync`.
- **Фикс:** метод переписан; индентация в норме; `CompactAsync` добавлен обратно после восстановления файла.

#### Компакция запускается без backup — **fixed**, 2026-08-17

- **Источник:** `Core/Sessions/ContextBackupStore`; `MainViewModel.CompactAsync`.
- **Симптом:** сжатие может потерять исходный разговор; нельзя восстановить.
- **Причина:** нет snapshot перед заменой conversation.
- **Фикс:** **бэкап перед компакцией**; `CompactAsync` не сжимает без успешного бэкапа; snapshot всего разговора в `backups/<id>-<timestamp>.json`; формат **побайтово такой же**, как sessions; restore = переименовать в `sessions/<id>.json`; `SessionStore.Serialize` public; GC держит **5 последних**; `ContextBackupStoreTests` (3); ошибки компакции наружу не бросаются, бэкап снят.
- **Дополнительно:** `ContextMaintenance` использует `ContextBackupStore`; backup path `backups/`; session legacy backup `backups/`; owner's manual backups not deleted.

#### `FindCompactionBoundary` семантика `keepRatio` была перевёрнута; границы слишком агрессивны — **fixed**, 2026-08-16

- **Источник:** changelog «компактовка v2»; `ContextCompactor.FindCompactionBoundary`.
- **Симптом:** раньше контекст сжимался до **30%**, а желаемое — сохранить **50% хвоста**; огромные сообщения могли съедать бюджет; в большом окне можно не сжимать сильнее, чем нужно.
- **Причина:** `keepRatio` означал не «доля хвоста сохраняемая дословно», а противоположное; границы не учитывали `windowSize`.
- **Фикс:** `FindCompactionBoundary(messages, keepRatio, windowSize)`; `keepRatio` = **доля хвоста, сохраняемая дословно**; default **0.5**; `window-cap ~70%` окна; `CompactKeepRatio` (`"0.5"`, запятая допустима); settings row `CompactKeepRatio`; `ParseKeepRatio` удалён позже.
- **Семантика transcript:** без обрезки, если сегмент влезает в **60%** окна; иначе общий бюджет на все сообщения; раньше фиксировано **2000 символов на сообщение**.
- **Тесты:** `ContextCompactorTests`: keepRatio, window-cap, truncation/no truncation, prompt structure.

#### Суммаризация теряла конкретику; нужен лучший prompt — **fixed**, 2026-08-16

- **Источник:** changelog «компактовка v2»; `ContextCompactor.BuildTranscript`; `MemoryExtractor`.
- **Симптом:** после компакции идентификаторы, договорённости, текущее состояние и незакрытые нити могли потеряться.
- **Причина:** слабый summary prompt; per-message truncation; нет merge с предыдущим резюме.
- **Фикс:** новый prompt суммаризации:
  - verbatim identifiers: пути, символы, settings, id;
  - merge с предыдущим резюме;
  - verbatim quotes договорённостей;
  - секции **«Незакрытые нити»** и **«Текущее состояние»**;
  - `ContextCompactor.BuildTranscript` public shared.
- **Связанный фикс:** автоизвлечение до **5 фактов** `source=compaction` в `memories/`, best-effort, thinking off, не роняет компакцию; `MemoryExtractor`; `MemoryStore`; `memory_add` / `memory_delete`; `SaveMemoryClassifiedAsync`. Позже main использует L1/L2/L3 + memories pipeline.

#### Потолок итераций был слишком мал — **fixed**, 2026-08-16

- **Источник:** changelog «компактовка v2»; `AgentLoop`.
- **Симптом:** агентный цикл останавливается раньше, чем длинный ход может завершиться.
- **Причина:** дефолт `maxIterations = 8`.
- **Фикс:** дефолт **8 → 50**; самоограничение через `sanity_check`-nag; `AppSettings.MaxIterations` default **50**, `0` = infinite; `SanityCheckInterval` default **20**, `0` = disabled; `AgentErrorEvent("reached iteration limit")` только если задан и исчерпан. Жёсткий потолок **50** оставался предохранителем; позже default sanity check **20**. `sanity_check` может быть отключён profile `StateBlock=off` → `SanityCheckInterval=0`.

#### `sanity_check` nag смешивался с компакцией / состоянием — **fixed**, 2026-08-16 → 2026-08-19

- **Источник:** `Core/Probes/LlmProbeClient`, `SanityCheckTool`, `StateBlock`, `StateBlockBuilder`, `AgentLoop`.
- **Симптом:** длинный ход требует самопроверки; `nag` нужно видеть в каждом render; формат не должен ломать `<state>`.
- **Причина:** nag раньше подмешивался в meta-блок / отдельно; `StateBlock` rendering mismatch; logs.
- **Фикс:** `sanity_check` — обязательное поле «что делаю / есть ли прогресс»; output to `logs/sanity.md`; ordinal probe **0–9 + entropy**; nag after **20 iterations** in meta block; `sanity_check` resets counter; `nag` field inside `<state>`; `StateBlock.WithNag`; `StateBlockBuilder`; `LlmProbeClient`. **`SanityCheckInterval`**, reset logic, nag semantics; `StateBlock.Build`; `nag=...`.
- **Прочее:** `SanityCheckToolTests`, `StateBlockTests`, `MemorySurfacer` nag interactions `mem_nag`, `mem`, `pair`. `sanity_check` output specs remain **на русском**, instructions translated to English.

#### Промпты компакции / L1-L3 / извлечения фактов на русском — **fixed**, 2026-08-18

- **Источник:** changelog (2026-08-18); «Аудит промптов → English» 2026-08-18.
- **Симптом:** модель лучше понимает instructions по-английски; нужно единообразие.
- **Причина:** часть промптов была на русском.
- **Фикс:** instruction prompts (compaction, L1-L3, facts extraction, nag, sanity_check probe, Orchestrator director) → English; output specifications remain **на русском**: layer / facts / summary content; **Russian `SummaryMarker` сохранён** для совместимости со старыми summaries; тесты переведены на English substrings. **Backlog:** audit/translate remaining instructions, owner supports.
- **Правило:** ни одной константы промпта в коде; prompts in `config/prompts.json` / `PromptCatalog`; `MemoryExtractionSystem` in PromptCatalog; UI `SummarizationView`. Позже `PromptProfile`, `PromptCatalog`, `SummarizationViewModel`.

#### `MemoryLayerPipeline` / L1-L3 rotation — **implemented**, 2026-08-17/18 → 2026-09-01

##### Конвейер L1/L2/L3

- **Источник:** `Core/Memory/MemoryLayerPipeline`, `LayerMemory`, `MemoryLayerStore`, `ContextMaintenance`, `MainViewModel`.
- **Структура:** L1 — биография/идентичность; L2 — планы/цели; L3 — эпизоды; `sessions/main/layers.json`; per-session `sessions/<id>/layers.json`; `MemoryLayerStore`.
- **4 изолированных LLM-вызова:**
  1. merge L1+L2 → Temp;
  2. validation → facts;
  3. segment **50%** chat → L3;
  4. check / reconciliation → facts.
- **Mechanical rotation:** Temp→L1, L3→L2.
- **Facts:** `memories/`, `source=compaction`; `MemoryExtractor.MaxFacts`; `MemoryClassifier.FlushTargets`.
- **Validation:** main — **2 validations → facts + diary**; non-main `validate=false`, only core rotation, no facts; L1/L2/L3 non-main «lite layers»; `MemoryLayerPipeline.RunAsync(validate:)`.
- **System prompt:** layers injected into system prompt every build; per-session `SessionLayersBlock`; non-main profile + layers; main always. 
- **Diary:** `DiaryStore`, `diary.md`, one dated episode per main compaction; source — fresh L3, no extra LLM call; human-readable validator. Backlog reiterated.
- **CompactMainAsync** (earlier name): backup → pipeline → `layers.json` → history shrink; `CompactLayersAsync(boundary,isMain)`.
- **Conditional flow:** layers pipeline steps aborted on failed critical stages; `ContextBackupStore`.
- **FSM contract:** `ContextMaintenance` auto/manual compaction; `ChatStateMachine`; `Ui(SetStatus,SetGenerating,PersistViews)`; request while `Generating`; `Compacting`; queued request; nothing to compress; error leaves history unchanged; `FSM` order.
- **Migration:** `sessions/main.json` → `sessions/main/chat.json`; legacy summary from system → L1 seed; source in `backups/`; `EnsureMainMigrated`; `MainAgent.ChatFileId="chat"`.
- **Non-main migration:** `migrate_sessions.py`, dry-run + `--apply`; **5** non-main sessions with `SummaryMarker`; flat summary → L3; `SummaryMarker` system message removed; base empty; **5 uncompressed + main untouched**; backups not deleted; date 2026-09-01.
- **UI:** `SummarizationView` session-centric; per-session `layers.json`; `SaveLayers` / `ApplyProposedLayers` / `RerunPipeline`; backup + write selected session; `Expander`; `StoreForSelected()`; L1/L2/L3; `SummarizationViewModel`.
- **Owner-originated future:** `last_compaction` field in `StateBlock`, or injected «compaction happened» message; `Diary`; proposed 2026-08-18, **not implemented** in this journal.

##### Bugs inside L1/L2/L3 pipeline

1. **`MemoryLayerPipeline.RunAsync`, branch L1 empty / L2 full / L3 empty — open finding, 2026-09-04.**
   - **Симптом:** old L2 can end up duplicated in both L1 and L2 in system prompt.
   - **Причина:** `L2 = hasL3 ? current.L3 : current.L2`; when `hasL1=false`, `hasL2=true`, `hasL3=false`, old L2 placed into output L1 and L2.
   - **Фикс:** not applied; proposed `L2 = hasL3 ? current.L3.Trim() : string.Empty`. Reachable by manual `layers.json` edit though normal cascade can't.
2. **Facts count inflated — open finding, 2026-09-04.**
   - **Симптом:** status reports `+{result.Facts.Count}`, but actual facts saved are `Take(MemoryExtractor.MaxFacts)`.
   - **Причина:** model can return more than cap; status counts raw returned facts, not saved.
   - **Фикс:** not applied; count actually saved `Take(MemoryExtractor.MaxFacts).Count`.
3. **`_surfacer.Clear()` called twice — open finding, 2026-09-04.**
   - **Симптом:** surfaced pool cleared in `RunAsync` + `CompactLayersAsync`.
   - **Причина:** duplicated call.
   - **Фикс:** not applied.
4. **`ContextMaintenance` test race `MemoryEnabled` — fixed, 2026-09-17.**
   - **Симптом:** unrelated `MemoryNag`, `memory_list`, `SimilarPairs`, etc. failed in gate; test backed up `MemoryEnabled` but restored wrong value.
   - **Причина:** xUnit runs classes parallel; my test restored `MemoryEnabled` but picked up another test's transient `false`.
   - **Фикс:** `[Collection("memory-settings")]` on `SessionController`, `MemorySurfacer`, `MemoryToolGate`, `ToolOutputCap`, `StateBlockBuilder`, etc.; serialize all classes reading/writing `MemoryEnabled`.

#### `SummaryMarker`, transcript language, prompt `MemoryExtractionSystem` — **fixed**, 2026-08-18 → 2026-08-22

- **Источник:** `ContextCompactor`, `PromptCatalog`, `MemoryExtractionSystem`.
- **Симптом:** memory extraction system prompt lived as constant; instructions language mismatch; legacy summaries.
- **Причина:** prompt scattered / hardcoded; old Russian `SummaryMarker`.
- **Фикс:** `MemoryExtractionSystem` in `config/prompts.json`, UI-visible `NewStep` / `ApplyTo` / preview; `SummaryMarker` retained; English instructions + Russian output; `SummaryMarker` compatibility.

#### Context budget guard / `CompactionReserveTokens` / `FindCompactionBoundary` — **fixed**, 2026-08-22

- **Источник:** `ContextMaintenance`, `ContextCompactor`, `DiagnosticsViewModel`, `PromptPipeline`.
- **Симптом:** magic `1000` ×3; budget checks not knowing reserve; guard before send failure; silent budget failures.
- **Причина:** reserve for service LLM calls not centralized; `EnsureContextBudgetAsync` outside `try/catch` + FSM.
- **Фикс:** `ContextCompactor.CompactionReserveTokens`; `EnsureBudgetAsync`; `ContextBudgetGuard`; `CountNextTokensAsync`; `ServerProps.LastPromptTokens`; `LastActualPromptTokens`; budget check `COUNT + reserve + image`; `ContextOverflowException`.
- **Silent failures:** `GenerateWithBudgetAsync` failure in budget check no longer silently kills turn; `StatusText`, `SaveCurrent`, normal finish; OCE rethrow; message not left unsaved; `ResumePendingChain` guard `_chatState.IsBusy` rather than `IsGenerating`.
- **Token counting:** no estimates; server `/tokenize`; `InvalidOperationException` if server can't return exact number; preview uses exact same pipeline.

#### Session memory layers renamed / per-session rotation — **fixed**, 2026-09-01

- **Источник:** changelog (41); `ContextMaintenance`; `MemoryLayerPipeline`.
- **Симптом:** only main had mechanism; non-main had flat summary; session-specific history lost; separate `ExtractMemoriesFromSegmentAsync`.
- **Причина:** `CompactMainAsync` main-only; `CompactAsync` non-main flat; per-session store absent.
- **Фикс:** `CompactLayersAsync`; `StoreFor`; `layerStoreFactory`; main shared `MemoryLayerStore`; non-main `sessions/<id>/layers.json`; `validate=isMain`; facts only main; diary only main; `DeactivateUnusedShelves`; `SessionLayersBlock`; dead `ExtractMemoriesFromSegmentAsync` removed. 

#### Compaction preview / rendering — **fixed**, 2026-08-21 → 2026-08-22

- **Источник:** `CompactionPreview`, `ContextMaintenance`, `MainViewModel`, `ChatView`.
- **Симптом:** preview re-render quadratic; preview panel state scattered; compaction preview not matching actual; stream output throttled poorly.
- **Причина:** per-token `RunOutput += token`, per-token rendering; preview panel in VM.
- **Фикс:** `CompactionPreview` observable; `IsActive`, `Preview`, `Stage`, `ShowPanel`, `Begin`, `NewStage`, `Append`, `Publish`, `Flush`, `End`; **50 мс throttle**; staged output; preview + turn shared `SystemPromptAssembler`; `ChatView` subscribes `Compaction.Preview`. `SummarizationViewModel` output buffer + **50 мс**; `StreamServiceCallAsync`; `ICompletionSource`. 
- **Owner concern:** preview says compaction panel visible but content not matching; invariant «превью и ход совпадают».

#### `ChatLog` compaction / rollback / IDs — **fixed**, 2026-08-22

- **Источник:** `Core/Chat/ChatLog`.
- **Симптом:** compaction and rollback could reuse IDs, mutate list inconsistently, views stale, IDs assigned externally; deletion/truncation bugs.
- **Причина:** conversation `_conversation` plain `List`, external ID assignment, manual RebuildMessageViews / SaveCurrent.
- **Фикс:** `ChatLog`; monotonic stable IDs; **System always Id=0**; external IDs only raise counter; no reuse after compaction/rollback; `SetNextMessageId` only forward; `CopyRange`; `RemoveFrom`; `ReplaceAll`; `TruncateKeep`; main `TruncateKeep`, branch `ReplaceAll`; `ChatLog.Changed` → `RebuildMessageViews`; `Save`. 
- **ID rendering:** `ChatMessage.Id`, `SessionData.NextMessageId`, `<id=N>`, `StateBlock.MsgId`, `message_edit_content`, `ToolContext.GetMessageById/SetMessageContent`, `MessageIdNote`. IDs preserved; no renumbering; no deletion, only replacement pointers; rollback rebuilds views. Pairing `tool_call→tool_result` preserved.

---

### 1.4. Тулзы / полки (tools / shelves)

#### `ToolRegistry`: массивы, списки, словари, bool, `object` не биндились — **fixed**, 2026-08-05 → 2026-08-18

- **Источник:** problem C; `Core/Tools/ToolRegistry`; `QwenOutputParser`; `PythonStyleJson`.
- **Симптом:** `JsonTypeOf` заявлял `array`, `Convert` не биндил; parser возвращал аргументы строками; non-string args рендерились `PythonStyleJson`; template/JSON round trip не замыкался.
- **Причина:** converter поддерживал только простые scalar types; Qwen tool-call JSON arguments; `string[]`, `int[]`, `Dictionary`, list, array.
- **Фикс:** `Convert` разбирает JSON для arrays / lists / dictionaries / `string[]` / `int[]` / `Dictionary`; single value → one-element collection for array / `List`; `object` → `JsonNode`; bool case-insensitive; JSON parsing; `PythonStyleJson`; tests `Collections_ArrayParams_ParsedFromJsonStrings`, `Collections_SingleValue_FallsBackToSingleElement`, `Collections_ArrayParams…`, `Collections_ArrayParams`, `Collections_SingleValue`; total **+2**, **+C+E**; `ToolRegistry.Convert`. **C+E final**, 2026-08-18.
- **Related:** `JsonTypeOf`, `ToolRegistry.Register`, `ReflectionToolProvider`, `IToolProvider`, `ToolEntry`, dynamic MCP-style registration, duplicate name exception; `execution.Tool == null` supported.

#### `ToolRegistry`: silent last-wins duplicate `[Tool]` name — **fixed**, 2026-08-22

- **Источник:** changelog (7).
- **Симптом:** duplicate tool name silently hid an instrument.
- **Причина:** silent `last-wins`.
- **Фикс:** fail-fast exception on duplicate `[Tool]` name; `Register(entry)` duplicate exception; stable sorting; `ReflectionToolProvider`. Previously plugin tools required `Register`, MCP future.

#### `ToolRegistry.ExecuteDetailedAsync`: OCE converted to `"Error: ..."`, loop continued — **fixed**, 2026-08-22

- **Источник:** changelog (7); `Core/Tools`.
- **Симптом:** user cancellation during tool execution looked like tool error; agent loop kept going.
- **Причина:** `OperationCanceledException` (OCE) caught as generic error / returned string.
- **Фикс:** OCE rethrown; no conversion to `"Error: ..."`; system-wide OCE rule. **OCE always propagates**; no swallowing. **7 places** fixed in same wave: `LlmCompletionClient.CountTokensAsync`, `ToolRegistry.ExecuteDetailedAsync`, `EditDiagnostics`, `RoslynService.TryApplyIncrementalAsync`, `MemoryClassifier.ClassifyDetailedAsync`, `MemoryLayerPipeline.TryCompleteAsync`, `MainViewModel.ExtractMemoriesFromSegmentAsync`.

#### `GrepTool` output too large; include filter broken; scanning doesn't stop; ReDoS; match truncation — mixed fixed/open, 2026-08-22 → 2026-09-04

##### Fixed

- **Output caps requested by owner:** model got too-large responses.
  - `MaxMatches = 100`
  - `MaxOutputChars = 8000`
  - `MaxLineChars = 240`
  - truncated output gets hint **clarify pattern/include**; per-line cap; total cap; description informs model.
- **Scan after match limit:** `GrepTool` after **100 matches** stops scanning; `break`, not `continue`; don't enumerate rest files. Date **2026-08-22**; independently repeated 2026-08-22 «quality pass» and «Мелочи» fixed. 
- **Match timeout + unreadable files:** `MatchTimeout` **2 seconds** (ReDoS from model pattern); skip `UnauthorizedAccessException`. 
- **Other truncation pattern:** `GlobTool` `Take(200)` silently truncated → `... (N more — narrow the pattern)`.
- **Tests:** `ToolOutputCapTests` (+7); output truncation by matches/lines; read_file caps; large file guard; memory_list remainder; total **168/168** etc. 

##### Open

- **`grep include="*.cs"` returns no matches.**
  - **Symptom:** `grep` include filter `*.cs` silently returns `no matches`.
  - **Cause:** `Tools/Builtins/ProjectFiles.cs`, `Matcher.AddInclude("*.cs")`; FileSystemGlobbing patterns without `**` match only root level; recursive pattern needed.
  - **Workaround:** `**/*.cs`.
  - **Proposed fix:** in `Enumerate`, if pattern contains no `/` and no `**`, prepend `**/`. 
  - **Known grabelle recorded:** 2026-09-03; audit **2026-09-04**; **not fixed in code in journal**.

#### `ReadFileTool` / file reading output caps — **fixed**, 2026-08-22

- **Источник:** `ReadFileTool`; owner output-size request.
- **Симптом:** `Limit` limits line count, not response size; huge lines/files can flood context.
- **Причина:** no `MaxLineChars`, `MaxOutputChars`, total file size guard.
- **Фикс:** `MaxLineChars = 400`, marker `[+N chars]`; `MaxOutputChars = 32000`, hint `re-read from line N via offset`; `Offset`; **16 MB** guard, `use shell to slice it`; read chunks; `ReadFileTool` output caps; no reading giant file into memory. Tests `ToolOutputCapTests`.
- **Related:** `file_read`, `browser_extract`, `message_edit_content`, attachment `cap = 20000`, `cap 50KB` for `browser_fetch`.

#### `MemoryListTool` output cap — **fixed**, 2026-08-22

- **Источник:** `MemoryListTool`.
- **Симптом:** too many facts returned.
- **Причина:** no cap.
- **Фикс:** **200 facts** cap; tail `N more — do memory management`; constructor directory seam; tests. `memory_list`, `memory_get`, `memory_merge`, `memory_manage`. 

#### `ShellTool`: dangerous command checks false positives/false negatives; false claim in commit `e3a2cf2` — **fixed actual**, 2026-09-04 finding → 2026-10-13 real fix

- **Источник:** `ShellTool.DangerousPatterns`, `TryConfirm`, `ConfirmWindow`, `YoloMode`; commit `e3a2cf2` claimed **2026-09-04**.
- **Симптом:** naive substring checks:
  - `Contains("del ")` false-positive on `echo model` / `model `;
  - `rd`, `erase`, `del` at command end can be missed;
  - commit `e3a2cf2` **claimed** «word-boundary instead of naive substring», but diff did not contain it.
- **Причина:** `DangerousPatterns` naive `Contains`, not word-boundary; commit message / changelog honesty issue.
- **Фикс actual:** regex with word boundaries; patterns `del`, `erase`, `rd`, `rmdir`, `format`, `shutdown`, `taskkill`, `diskpart`, `remove-item`; added `rd`, `erase` (cmd.exe); **`rm` excluded intentionally** (no cmd.exe `rm`, `git rm` false positive); regex list source says `(del|erase|rd|rmdir|format|shutdown|taskkill|diskpart|remove-item)`. 
- **Important:** this is a **hint for `TryConfirm`, not a security boundary**; agent has full shell; `YoloMode` auto-approves. **Fix does not make shell safe by itself.**
- **Dates:** finding **2026-09-04**; actual fix **2026-10-13**; honesty note **2026-10-13**; original claim date **2026-09-04**.
- **Confirm preserved:** dangerous shell commands + session deletion confirmation; `ask_user` removed but `Confirm` not.

#### `ShellTool`: process killing, encoding, shell-safety — **fixed**, 2026-08-22 → 2026-10-19

##### Process kill / cancellation

- **Symptom:** cancelled long `dotnet build`, shell commands leave orphan processes; timeout leaves child processes.
- **Cause:** no process-tree kill on OCE; timeout doesn't clean up.
- **Fix:** `ShellTool`: OCE → `Kill(entireProcessTree)` + rethrow; `SelfBuildService`: kill process tree on **5 min** timeout and cancel; `ShellTool` pattern. `ShellTool` uses process trees, shared `HttpClient`. Date **2026-08-22**, **2026-08-22 (9)**, **2026-10-13**.

##### Shell-safety instruction incident

- **Source:** `ShellTool.DangerousPatterns`; `TryConfirm`; `YoloMode`; `Confirm`. Word-boundary hints are not permission boundary. Lessons below.

#### `ScreenshotTool` UI freeze / artifact finalize failure — **fixed**, 2026-08-22

- **Источник:** `ScreenshotTool`, `MessageMetaStore`, `FinalizeAsync`, agent screenshots.
- **Симптом:** screenshots regularly froze WPF window; `Thread.Sleep(250)` on UI thread; GDI+ capture + PNG encoding on UI; `FinalizeAsync` can kill turn though screenshot already saved.
- **Причина:** instrument runs on UI thread; blocking sleep; CPU work on UI; artifact binding failure not isolated.
- **Фикс:** `Thread.Sleep(250)` → `Task.Delay`; capture + PNG encode → `Task.Run`; `FinalizeAsync` failure no longer kills turn; `Screen.PrimaryScreen` null guard; screenshot remains on disk. Tests **174/174**; test-gate. Screenshot is already on disk when `FinalizeAsync` fails; message artifacts in `MessageMetaStore` live under `sessions/main/artifacts/msg_<id>/`. **`downloads/` is `browser_download`, not screenshots.**

#### `MessageMetaStore` artifacts / attachment incidents — **fixed**, 2026-08-19 → 2026-08-22

##### Stable IDs + artifacts

- **Symptom:** attachments can't reference message; big tool output can't be externalized; screenshots/images attach to wrong message; render markers absent for tool outputs.
- **Cause:** no stable message IDs; artifacts attached to `msg_0` placeholder; no per-message artifacts; rendering only inserts markers in user case.
- **Fix:** `ChatMessage.Id`, `SessionData.NextMessageId`, `MessageMetaStore`, artifact folder `sessions/<id>/artifacts/msg_<msgId>/`, currently main `sessions/main/artifacts/msg_<id>/`; `AddArtifact`, `GetArtifacts`, `RemoveArtifacts`, `MessageMetaStore.RemoveArtifacts(msgId)` returns number of removed files; `AgentLoop` moves artifacts `msg_0` → `msg_<realId>`; `AttachImageTool` `attach_image(msgId,path)`; `LoadImageTool` `load_image(paths)`; `RemoveAttachmentsTool` `remove_attachments(msgId)`; `RenderResult`, `MultimodalContext`, `MultimodalData`, `media_marker`, base64 provider; `message_edit_content`. `MessageMetaStore.ClearArtifacts` removed because never called. `MultimodalContext.BuildAsync`. 
- **Attachment queue incident:** during `IsGenerating`, `AttachFiles`, `PasteImage`, `RemoveAttachment` no longer blocked; backend `GetQueuedMessage` / `SendNowAsync`; UI `CanInteract` removed. `SendAsync` reports failed attachments by name in `StatusText`; images aren't silently dropped. `PendingAttachment`, `MessageAttachment`; image preview cached; full `BitmapImage` no longer decoded on every layout; `HorizontalScrollBarVisibility`, `Stretch`. 
- **Related `load_image` + `remove_attachments`:** attach → see → remove → clean; `RemoveAttachmentsTool` frees context; no pairing break, replacement on `message_edit_content`. 

#### Atomic writes for agent files; CRLF; encoding; file-edit rules — **fixed + permanent rules**, 2026-08-16 → 2026-10-19

##### Atomic file writes

- `AtomicFile.WriteAllText` (`Core/Serialization`): temp + `File.Replace`, atomic on NTFS; half-written files prevented. `write_file`, `edit_file`, `SetContent`, agent files; `SessionStore`, `MemoryStore`, etc. Unique temp suffix; no half-documents entering Roslyn + rebuild. 
- `AtomicFile` retry backoff **50 / 150 / 400 / 900 ms**; last resort direct write; error «Не удается удалить заменяемый файл»; antivirus/indexer holding fresh file; tests `AtomicFileTests`, rewritten failure test locking target rather than name collision.

##### CRLF

- `AgentLoop.csv` had mixed line-endings (CRLF + LF from old python patches); normalized to **LF**; multiline `edit_file` matching failed. Date **2026-08-16**. (Source names `AgentLoop.csv`, not `.cs`.)
- `Render` checked `assets/chat_template.jinja` against HF Qwen3.8-27B; byte-identical; 2026-08-15.

##### Encoding incidents

1. **2026-08-22:** incident **destroying `MainViewModel.cs`** separate; see §1.5.
2. **2026-08-25 (38):** `ProfilesEditorView`; shell `Set-Content`; UTF-8 read as cp1251; reverse conversion cp1251→UTF-8; compare; reminder files only through Edit. 
3. **2026-08-25 (39):** `SummarizationView`; shell `Set-Content`; UTF-8 read as cp1251; reverse conversion; line-by-line check; **SECOND similar case**; **1 hour** repair in first incident; rule hardened. First incident also **regex mass edit + lost line breaks + 1 hour manual repair**.
4. **2026-10-19:** `Pigeon.Server/Mcp.cs`; PowerShell round trip; PS 5.1 reads UTF-8 as cp1251; restore reverse conversion; lesson file edits **only `edit` tool, never `Get-Content|Set-Content`**. 

##### Permanent editing rules

- `refactoring.md` says **final strictest rule**: contents changed **ONLY with Edit tool**; shell only for build/test/git/delete whole files. 
- Also recorded earlier **Permanent rules**: files only Edit or `[IO.File]::WriteAllText` with ready content; no `Get-Content` arrays in `Set-Content`; after ANY bulk edit run build+tests immediately. 
- No PowerShell `Set-Content`; no shell content edits; no PowerShell array `Get-Content` → `Set-Content -NoNewline`. 
- Agent own `write_file` / `edit_file` atomic. 
- **MoE incident:** regex mass replacements; MoE model erased line breaks in 2k-line file; check collisions; `csharp_rename` preferred over regex; `edit` not regex. 
- **Findings restoration:** comments restored verbatim; no silent data loss; honesty.

#### Roslyn / C# tools — **fixed**, 2026-08-05 → 2026-09-17

##### Shared workspace / reload

1. **4 independent `RoslynService`, memory + reload — fixed 2026-08-05.**
   - **Symptom:** hundreds of MB per `MSBuildWorkspace`, repeated reloads; `RebuildSelfTool.cs:12`, `CSharp*Tool.cs`.
   - **Cause:** one service per tool.
   - **Fix:** single `RoslynService.Shared`.
2. **Full reload on every `.cs` change — fixed 2026-08-16.**
   - **Symptom:** full `OpenSolutionAsync` on any `.cs`; slow; hundreds of MB.
   - **Cause:** coarse invalidation.
   - **Fix:** `TryApplyChanges` incremental reload; `.cs` documents replace text in live workspace; `.csproj`, `.slnx`, props or failed incremental step → full `OpenSolutionAsync`. `RoslynService.ApplyChangesAsync`; `CSharpRenameCore`.
3. **Invalidation scans too much / misses `tools` + `tests` — fixed 2026-08-16.**
   - **Symptom:** changed files in `tools/`, `tests/` don't reload; stale diagnostics; or full reload triggered by foreign changes. Earlier invalidation scanned only `src/`.
   - **Cause:** scan scope too narrow then too broad.
   - **Fix initial:** scan whole workspace except `run`, `bin`, `obj`; then narrowed to `src`, `tests`, `tools` + root. 
4. **False full reload from foreign directories — fixed 2026-08-22 (4).**
   - **Symptom:** `SourcesChangedSince=true`, `FindDocument` can't find file, triggering full `OpenSolutionAsync` on every Roslyn call; hundreds of MB; false positives.
   - **Cause:** invalidation walked **1009 .cs**; **868 (86%) NekoBot** reference app outside solution; `Sandbox`; changed foreign `.cs`, e.g. agent-created `Sandbox`; FindDocument miss; plus Sandbox/other files. NekoBot is reference outside solution. 
   - **Fix:** scan only solution dirs `src`, `tests`, `tools`, workspace root; don't stat/scan `NekoBot`, `Sandbox`, `run`, `bin`, `obj`, other foreign dirs; no false reloads; no extra stats. 
5. **OCE treated as «increment failed» → full reload — fixed 2026-08-22.**
   - **Symptom:** cancellation triggers heavy full workspace reload.
   - **Cause:** OCE caught as failure of `TryApplyIncrementalAsync`.
   - **Fix:** OCE rethrown; no full reload on cancellation. 
6. **`Shared` race — fixed 2026-08-22 (4).**
   - **Symptom:** parallel calls break `_workspace.Dispose()` + `OpenSolutionAsync`; xUnit parallel classes; perhaps contributor to `RoslynServiceTests` flaky.
   - **Cause:** singleton called from tools + tests without synchronization.
   - **Fix:** `SemaphoreSlim(1,1)` around `GetSolutionAsync`; snapshot; no parallel workspace dispose/open. 
7. **`SourcesChangedSince` / `FindDocument` mismatches — fixed by scope scan.**
8. **Rendering `GetText()` trailing trivia bug — fixed 2026-09-17.**
   - **Symptom:** `oldNamespace='Ns1\n'`.
   - **Cause:** `GetUnescapedText` / `GetText()` includes trailing trivia.
   - **Fix:** `Name.ToString()`. 

##### `CSharpRenameCore` / `csharp_rename` safety

- **Owner context:** «у меня ощущение что у тебя недостаток простых инструментов»; insufficient simple tools; CodeLens reference counts; regex mass replacement fear; MoE incident erasing line breaks; check name collisions before renaming; tools should optionally save reports. 
- **T1 `csharp_reference_report`:** batch CodeLens; `members` / `types`; access / kinds / maxRefs / minRefs / limit; `saveDetail`; output `reports/reference_report_<type>.md`; short in chat + full to file; zero refs = candidate not proof; `[XAML:]`, `[Tool]` via reflection; delegate indirection; **count = usages, declaration not included**; XAML cross-check. `T1` + `saveDetail` originated owner idea.
- **T2 `csharp_rename`:** `CSharpRenameCore`, pure `Solution→Outcome`, in-memory `AdhocWorkspace`, trial rename, compile affected projects, diagnostic diff before/after; cancel on collisions `CS0102`; no writes; reserved keyword checks `SyntaxFacts.GetKeywordKind` + `IsReservedKeyword`, contextual legal; ambiguity list + disambiguation `file` / `line`; explicitly rename declaration token; `FindNode`; span starts with modifier; `RoslynService.ApplyChangesAsync`; write disk + apply; `_loadedAt=Now`; **7 tests**. 
- **T3 `csharp_move_type`:** `CSharpMoveTypeCore`; v1 top-level only; nested / partial honest refusal; conservative usings; `OldNs.Type` → `NewNs.Type`; boundary checks; `+using NewNs`; `RemoveNode(KeepNoTrivia)`; **8 tests**. 
- **Rejected T5:** method complexity metric rejected by owner, «не очень хорошая метрика». 
- **Possible later:** move member / delete member with `reference_report`; not accepted as done. 
- **Architecture guard T4:** `ArchitectureGuardTests` (3): Core TFM no `-windows`; no `WindowsDesktop.App`; no `UseWPF`; no `UseWindowsForms`; no `ProjectReference` on App; structure protects layering. Build **20260917-201458**, **400 tests**; commits `f02a257`, `3c82126`, `c6102e7`. 

##### Roslyn 5.6 API mismatches discovered (concrete lessons)

- No `Document.SaveAsync`; write `File.WriteAllText` + `ApplyChangesAsync`. 
- No `Solution.GetDocument(string)`. 
- No `SyntaxFacts.IsKeyword(string)`. 
- `ProjectId.Create()` → `CreateNewId`. 
- `GetDescendantNodes` → `DescendantNodes`. 
- `FieldDeclarationSyntax.Declarators` → `Declaration.Variables`; declarator `Identifier` not `Name`. 
- `ITypeSymbol.IsPartial` → inspect syntax. 
- `Usings()` → `ChildNodes`. 
- `GetUnescapedText` → `Name.ToString()`. 
- `FindReferencesAsync` returns **usages only, no declaration**; separate `ReferencedSymbol` family; dedup by position. 
- `AddProject(projectId, name, assemblyName, languageName)` — language on **4th** argument. 
- In-memory `FilePath` empty; `Location.path = cwd + name`; map by syntax-tree identity. 
- XML docs ship in NuGet packages `~/.nuget/packages/microsoft.codeanalysis.*.xml`; no internet needed; tree ADSL+VPN. 

##### Flaky `RoslynServiceTests` / test-gate incident — **mitigated, root cause unknown**, 2026-08-17 → 2026-09-17

- **Symptom:** `RoslynServiceTests` 3 heavy tests (MSBuildWorkspace loading solution) fail only in `rebuild_self` gate; in manual runs pass **8+**, including exact build→test. On **2026-08-17 07:24** and **07:26** all **3** failed; first test **~0.9–4.4 s**, rest instantly → «broken singleton»; root cause not found; `-v q` hid errors. 
- **Cause hypotheses in journal:** broken singleton; concurrency MSBuild processes; parallel load; `Shared` race; cache; flaky. `Shared` race was separately fixed 2026-08-22. 
- **Mitigation:** `rebuild_self` gate logger `console;verbosity=normal`, tail **6000**; retry run after **10 s**; flaky fails once, real fails twice. 
- **Flaky tests general:** `RoslynServiceTests` stable Release but sensitive to parallel load; `Thread.Sleep(20)` → **60 ms** in `MemoryStore` / `SessionStore` because Windows timer **~15.6 ms**; xUnit class serialization `[Collection]`; test-gate; **no test redesign**; test race not proof. 

#### `QwenOutputParser` / `QwenChatTemplate` parsing incidents — **fixed**, 2026-08-16 → 2026-08-22

##### Unclosed `<tool_call>`

- **Symptom:** generation truncated mid-`<tool_call>`; content before marker cut; output empty / «ответ без ответа»; arguments truncated. 
- **Cause:** parser cut content at `<tool_call>` marker when `ToolCalls` empty. 
- **Fix:** preserve full content including break point; no throwing away text; `QwenOutputParser` test. 
- **Related `MessageViewModel` stream:** `FlushStreaming`; `_streamActive`; final parsed output; no chunks after `ApplyParsed`. 

##### Meta / state / template rendering

- `MetaBlock` replaced by `StateBlock`; `<state>...</state>`; prefill into think; `StateBlock.SplitLeading` removes leading block; `QwenChatTemplate.Render(metaBlock:)` replaced by `stateBlock`, `RenderResult`, `multimodal`. 
- `QwenChatTemplate` always-thinking; `PreserveThinking`; `ReasoningEffort`; `xhigh` / `medium` / `low`; official `assets/chat_template.jinja`; instructions; `MessageIdNote`; `toolsInstruction` typo fixed; `toolsInstruction` static readonly. 
- `QwenChatTemplate.AppendAssistant`; `Render` mutation finding remains **open** in source. 

#### `StructuredCompletion` / service LLM calls / `submit_result` — **fixed**, 2026-08-16 → 2026-10-13

- **Symptom:** low-quant models don't call `submit_result`; generated output lost; service calls return null; summarization weak. 
- **Cause:** tool-only extraction too brittle on low quants. 
- **Fix:** `StructuredCompletion.ExtractResult`; prefill in think for structured calls **«…Then I will call the submit_result tool…»**; textual fallback after **closed think** if no tool called; **unclosed think = aborted → null**; `submit_result` wrapper `ServiceCompletionClient.CompleteStructuredAsync`; `null` = model didn't call tool; `StructuredCompletion.FallbackContent` removed; `CompleteStructuredAsync`; `StreamServiceCallAsync`. 
- **Related:** `ServiceCompletionClient`, `ICompletionSource`, `CompletionSourceFactory`, `ServiceMaxTokens = 60k`, `Generation`, `submit_result`, `MemoryExtractionSystem`, `MemoryLayerPipeline`, `ContextMaintenance`, `SummarizationViewModel`. 
- **`SanityCheckTool` / other probes:** native logprob probes `LlmProbeClient`, `NativeProbePositionsAsync`, `ParseNativeProbePositions`, top-logprobs, entropy; no KV-cache impact on separate companion machine `Gemma4-E4B`, `RX570`, `<companion-host>:8001`. 

#### `sleep`, browser tools, `ask_user`, shelf details — see §1.4 Pigeon? No; see separate Browser and removed-feature sections

##### `ask_user` removed — **fixed by removal**, 2026-09-05

- **Owner decision:** `ask_user` is annoying; owner asked scale before removal; actual scope small. 
- **Measurements:** ~**10 files**; **9 actual calls** in traffic logs total. 
- **Removed:** `AskUserTool` `Core/Tools/Builtins`; `QuestionWindow`; `Ask` / `TryAsk`; `AskUser` routes; `ChatState.AwaitingUser`; transitions; `IsBusy`; diagnostic; tests (-6; +2 transferred to `AwaitingConfirmation`; -5 ask_user + -2 FSM; +2); mentions in `main-agent.md`, `ARCHITECTURE.md`, `docs/CONCEPTS.md`. 
- **Kept intentionally:** `Confirm`, `ConfirmWindow`, `ChatInteraction` confirmation, shell dangerous commands, session deletion confirmation; `AgentInteraction` `Confirm` / `TryConfirm`; `Confirm` pull model. 
- **AgentRuntime note:** `Ask` was removed as user-question feature; confirmation preserved. 
- **Tests:** final **330/330** (Core **260** + App **70**); Release **0/0**; preserved `Confirm`. 

#### Shelf UI / shelf tools details — **fixed + owner decisions**, 2026-09-02 → 2026-09-17

##### `ShelfState`

- `ShelfState.Activate` / `Deactivate`; `ShelfResult`; per-session `shelves.json`; immediate active; pending deactivation; `Reactivated`; `AlreadyActive`; `NotActive`; `Deactivated`; idempotent repeated marks no duplicate event; `ShelfState.Deactivated` domain event `(group, session catalog)`; only real transitions emit; `NotActive` no event; `MainViewModel.OnShelfDeactivated`. 
- **Symptom:** repeated click on pending re-marked; checkbox logic used only `active` not `active && !pending`. 
- **Fix:** `ToggleShelfCommand` direction from checkbox `on = active && !pending`; `RefreshShelfUi`; dispatcher-safe; state re-read on open; agent can toggle while menu closed; session changes restore. 
- **Popup UI incident:** `ContextMenu` couldn't inspect; Aero2 template rendered white block / artifact in dark popup. 
- **Fix:** separate `ShelfMenu` `UserControl`; `Popup`, not `ContextMenu`; `PlacementTarget`, `StaysOpen=false`, open/close tracking «was open»; close on click outside; toggle multiple shelves without reopening; custom `MenuItem` in `Dark.xaml`; transparent background, hover, `✓`, `Border`; `PanelBrush` etc. 
- **Owner request:** shelf menu `🗄`, inspect statuses `on / pending / off`, enable groups in advance before first prompt; same mechanism as agent tool toggles; **all off by default**; session presets later; counter `🗄 N`; per-session persist. 
- **`ToolGroupIndex`:** markdown table `| group | status | description |`; inactive = full prompt why to activate; active = tools from `ToolRegistry`, deactivate hint; instruction when task requires group activate; when no longer needed deactivate. 
- **Shelf tool responses:** activated/deactivated/already active list `[Tool]` group tools; `ActivateShelfTool.GroupToolNames`; reflection Core+App no registry build. 
- **Old UI cleanup:** chat `×` hidden for main; session delete confirmation; `CanDeleteSelectedSession`; remove `Clear` button (programmatic `MainViewModel.Clear` for Harness); `Skopirovat chat` no stretch; `+` / `📎` attachments moved; effort combo. 
- **`ShelfState.Deactivated` → UI:** `DeactivateShelfTool` + UI `ToggleShelf` no duplicate desktop special case; `DesktopOverlay.Hide()` only in `MainViewModel.OnShelfDeactivated`; event session catalog matching current session. 
- **Architecture:** `ShelfTools` moved Core; `ShelfState` Core/Tools; leak fixed; `ARCHITECTURE.md`; `Main` composition root. 

---

### 1.5. Сессии / персистентность

#### `MainViewModel.cs` уничтожен одной PowerShell-командой; восстановлен — **fixed**, 2026-08-22 (30); repeated lessons

- **Источник:** changelog (30); (31); `AtomicFile`; owner rescue.
- **Симптом:** `MainViewModel.cs` became **one line, 48,734 chars**; because `//` comments, compiler saw only start; **CS1513**; logic couldn't build. File length **48734**. 
- **Причина (my mistake):** PowerShell `Get-Content` returns array; filter; `Set-Content -NoNewline`; PS 5.1 joins array **without separators**; original command `Set-Content -NoNewline`. 
- **Recovery:** owner rule «последовательность >2 пробелов → перенос»; **2153 inserted newlines**; owner manual cleanup; targeted fixes; comments swallowed by `//` restored; 
- **Lost items / restoration:**
  - `ScanProbeBudget` removed constant → setting;
  - comments restored verbatim: `CompactAsync`; `_watcher.Renamed` (`AtomicFile` rename); one-off purge empty facts in ctor; comments and blank lines inside `MainViewModel`; comments cannot be recovered; restored gradually;
  - `_watcher.Renamed`; `AtomicFile` publishes writes by rename; 
  - full inventory **59 methods / commands**; **17 settings properties**; fields; dependencies; **tests twice consecutive 269/269**; 
- **Lost comments remain** in other files; logic intact. 
- **Permanent rules:** only **Edit tool**; no `Get-Content` arrays + `Set-Content`; `[IO.File]::WriteAllText` only complete prepared content; no `Set-Content`; final strictest: shell not for content; after bulk edits build + tests. Stricter rule added. 
- **Related earlier incident:** regex mass edit + line breaks lost + hour repair; encoding incidents. 
- **Related reminder:** «дом прав, файлы — только через Edit». 

#### Session storage: `SessionStore`, `ChatSessions`, `SessionController`, `Main` — **fixed**, 2026-08-05 → 2026-09-17

##### `SessionStore`

- **`SessionStore.List()` reads whole files for title — fixed.**
  - **Symptom:** session list reads every file completely.
  - **Cause:** title extraction reads full JSON.
  - **Fix:** `index.json` cache `id` / `title` / `updatedAt`, maintained in `Save` / `Delete`; files outside index read with streaming reader only metadata; corrupt index silently recovered; `SessionStoreTests`. `SessionStore.CurrentFormatVersion = 1`; `FormatVersion`; legacy files read `0`. 
  - **Date:** problem recorded earlier; **fixed** in changelog; 2026-08-22 `G`; problem table G. 
- **Atomic session writes:** `SessionStore` `chat.json`, `index.json`, `AtomicFile`; serialized under lock; `SettingsStore` lock; `MemoryStore`; `MemoryLayerStore`. 
- **Save / load:** `SaveCurrent`; `Save`; `Load`; `RestoreLastSession`; `PersistCurrentId`; `RefreshList`; `SaveCurrent(goalKey?)`, `purpose`, `SamplerKey`, `PromptKey`, `StateBlockKey`. 
- **Title:** `SessionStore.Save` optional `title`; `SessionInfo.ToString`, `SessionItem.ToString`, `Title` fallback `Id`, `DisplayMemberPath`. ComboBox previously showed `SessionInfo { Id = …, Title = … }`. Date **2026-08-21**. 
- **Session path:** `ChatSessions.Root`; `set_session_root`; session catalog injected; session path in system prompt absolute if root shifted, else `sessions/<id>/`; `SelfBuildPaths.WorkspaceRoot`. 
- **Main session:** `main` id; title `★ main-агент`; `sessions/main/chat.json`; `main-agent.md`; `MainAgent.DefaultIdentity`; cannot delete main; `EnsureMain`; `EnsureMainSession`; `EnsureMainMigrated`. 
- **Migration:** `sessions/main.json` → `sessions/main/chat.json`; `backups/`; L1 seed old summary; `MainAgent.ChatFileId="chat"`. Non-main migration separate. 

##### `ChatSessions` / `SessionController`

- **Session lifecycle:** `StartNew`, `Load`, `Delete`, `RestoreLast`, `SaveCurrent`, `ApplyProfileKeys`, `EnsureMain`, `RefreshList`, `PersistSessionId`, `ChatSessions`; `SessionController`; `SessionChanged`. 
- **Switch invariant:** **flush draft of OLD session → load new session → restore profile keys → clear transient state → restore draft of NEW session**; `DraftKeeper`; `flush draft old → restore draft new`; `surfaced-пул`; `MemorySurfacer.Clear`; `AnnouncementBoard`; `StripBakedSystem`. 
- **`SessionController` `Delete` current session — fixed.**
  - **Symptom:** deleting current session didn't fully reset profile keys; new empty session inherited deleted session profile.
  - **Cause:** `ChatSessions.StartNew` didn't clear VM/profile fields; `SessionController` not passed profile keys.
  - **Fix:** `Delete` current = log clean + keys null, matching `NewSession`; `SamplerKey`, `PromptKey`, `StateBlockKey`, previously `GoalKey`, profile fields reset; `SessionControllerTests`. 
  - **Also:** deleting current `ChatSessions.Delete` returns `StartNew`; notification instead of `bool`. 
- **Session restore last — fixed.**
  - **Symptom:** startup opened `main` instead of last session.
  - **Cause:** `LastSessionId` not persisted/updated/restored.
  - **Fix:** `AppSettings.LastSessionId` in `settings.json`; `PersistSessionId`; `LoadSession`, `NewSession`, `DeleteSession`, `RestoreLastSession`, `EnsureMainSession`; if last exists restore it; stale id removed by re-save; main fallback. 
  - **Date:** 2026-08-21. 
- **No session test clicks — owner lesson.**
  - **Symptom:** testing session paths by clicking `+` in own UI switches session; next turn goes to empty context. 
  - **Cause:** resident agent's continuity = `main` session history; own UI session switching is not safe test. 
  - **Rule:** don't test session paths by clicking in resident UI; `+` in chat toolbar switches session. 
- **Draft persistence:** `DraftKeeper`, `SaveCurrent`, session restore; owner continuity. 
- **`SessionData.Purpose`:** default `"chat"`; explicit `"research"`; legacy default; `Save` passthrough. 
- **`FormatVersion`:** Save stamps version; legacy version `0`; detect migration instead of archaeology. 
- **`ChatLog` session load:** `ReplaceAll` + `SetNextMessageId`; save IDs; no ID reuse. 

#### `AtomicFile` — **fixed**, 2026-08-22 → 2026-08-22 (30)

- **Atomic writes:** `WriteAllText`, temp + `File.Replace`, atomic NTFS; applied `SettingsStore`, `SessionStore`, `MemoryStore`, `MemoryLayerStore`, `BuildJournal`, `PromptCatalog`, `SessionStore`, `ChatSessions`, `PromptPipeline`, `ContextBackupStore`; diary/traffic append-only untouched. 
- **Unique temp suffix:** parallel writers no shared `.tmp`; `heartbeat-flush` vs `memory_add`; `AtomicFile` test; `memories/`; `settings.json`; `chat.json`; `layers.json`. 
- **Retry:** 50 / 150 / 400 / 900 ms; `AtomicFile` «can't delete replacement»; antivirus / indexer; direct write last resort; **MainViewModel** incident suggested it; accompanying fix 2026-08-22. 
- **TOCTOU / races fixed:** `WakeSignalStore.Send`; `TakeNext`; `MemoryStore.List`; `TrajectoryStore.Load`; `TrafficLog`; `ServerProps`. 

#### `SaveCurrent` on close / mid-generation close — **fixed**, 2026-08-21

- **Symptom:** closing app before completed turn loses user message / partial assistant output; closing mid-generation loses current turn. 
- **Cause:** `SaveCurrent` only after generated turns; `MainWindow.Closing` only `FlushSettingsSave`. 
- **Fix:** `MainWindow.Closing` calls `SaveCurrent()` before `FlushSettingsSave()`; `SaveCurrent` public; saves actual state at least user message; `Shutdown`; `AppLifecycle`. 
- **Condition:** partial output in view not necessarily in history on cancel; canceled partial `CommitCanceledPartial`, `FlushStreaming`. 

#### Settings persistence / `AppSettings` — **fixed**, 2026-08-21 → 2026-08-22

##### Heartbeat persistence

- **Symptom:** `HeartbeatEnabled` / `HeartbeatIntervalMinutes` changed but not re-saved; `Heartbeat` not persisted; `HeartbeatMode` etc. 
- **Cause:** manual property list omitted `Heartbeat`, `HeartbeatEnabled`, `HeartbeatIntervalMinutes`; fragile mapping; duplicate `Heartbeat`. 
- **Fix:** `ScheduleSettingsSave`; reflection list `PersistedSettingNames`; public `AppSettings` property names + matching VM names; add field + property → auto-save; final `SettingsStore<T>`, `AppSettings.Get()`. 
- **`AppSettings.HeartbeatMode`:** `"state_field"` / `"user_message"`, default `state_field`; UI ComboBox. 
- **`AppSettings` settings pattern:** `[SettingsFile("config/chat-profiles.json")]`, `[SettingsFile("...")]`, `SettingsStore<T>`, `AppSettings`, `[SettingsFile]`; atomic; relative paths anchored `WorkspaceRoot`. 
- **No settings mirror:** `AppSettings` singleton; observable views; no `ApplySettings`, `ToSettings`, `PropertyChanged` list; `ScheduleSettingsSave`, `FlushSettingsSave`. 
- **ApplySettings incident:** `ApplySettings` replacement boundaries wrong; deleted accidentally; restored; final `ApplySettings` forces `EnableThinking/PreserveThinking=true`. 

#### Chat profiles / session profile keys — **fixed**, 2026-08-25 → 2026-09-17

##### Owner decisions and incidents

- **Owner:** named profiles should live like settings, static and accessible anywhere, not per-session instance directories; increments (34)-(36) replaced; earlier `GoalProfile` / `GoalCatalog` / `GoalsEditorViewModel` removed. 
- **Owner:** find where to configure presets; editor hidden in Summarization; no creation from gear; fixed. 
- **Owner:** presets edited in **ONE place**, Settings tab; no separate windows / tabs; increment (39) reverts increment (38); `ProfilesEditorView`, `ProfilesEditorWindow`, `SelectedTabIndex`, `ScrollViewer`, `RefreshOptions`. 
- **Profile model:** `ChatProfiles`, `ChatProfileSet`, `SamplerProfile`, `PromptProfile`, `StateBlockProfile`; `config/chat-profiles.json`; `EnsureDefaults()`; default first; default can't delete; keys unique; keys can't rename; write-through; normalization `Reload`. 
- **Per session:** `SamplerKey`, `PromptKey`, `StateBlockKey`, null = default; `Purpose`; `FormatVersion`; `GoalKey` removed. `main` ignores prompt/state pieces, sampler applies; main uses identity. 
- **Turn wiring:** `GenerationOptionsExtensions.ToGenerationOptions(settings, SamplerProfile)`, `ResolveMaxIterations`, `SanityCheckInterval`, `ReasoningEffort`, `AllowedTools`, `MaxIterations`, `Tools`, result contract, `RenderSystemPrompt`, etc. 
- **Owner replacement:** `GoalProfile`, `GoalCatalog`, `GoalsEditorViewModel` removed; `GoalKey`, `GoalCatalog`, `GoalsEditor*`, `ProfilesEditor*` history. 
- **Session deletion profile bug fixed**, see above. 
- **Tests:** `ChatProfilesTests`, `SamplerProfileTests`, `ChatProfilesEditorViewModelTests`, `SessionControllerTests`, `Goal*` removed; totals across increments. 

#### `Memory` / `MemoryStore` persistence incidents — **fixed**, 2026-08-16 → 2026-09-04

- **Atomic memory file writes:** `MemoryStore`, one JSON per fact `memories/`; `index.md`; `MemoryStore.Update`; `MemoryStore.List`; `MemoryMergeTool`; `memory_merge`; `memory_delete`. 
- **`MemoryItem`:** `Content`, `Category`, `Emoji`, `Source`, `Created`, `Layers`, `CategoryLayers`, `EmojiLayers`, `LayersVersion`; `Category` / `Emoji` **removed**; generated `MemoryClassifier.TopName` / `TopEmojiOf`; no second source of truth. 
- **Facts insertion:** `MemoryStore`; `MemoryExtractor`; `MemorySurfacer.SurfaceOwnWrite`; `OnFactSaved`; `memory_add`; `source=compaction`; `MemoryAddTool`. 
- **Purge:** empty facts purge in `MainViewModel` ctor restored after incident; `MemoryStore` `List`; `MemoryMergeTool`; `memory_manage`. 
- **`PairsStore`:** `memories/pairs.json`; `Distinct`, `Pending`, `PendingPair`, ordered pair key; `Cleanup(aliveIds)`; `UnmarkDistinct`; `not_similar`; `memory_manage`. 
- **Memory migration:** `MemoryClassifier.FlushTargets`, `LayersVersion`, `CurrentLayerVersion = 1`, old layers reclassify; old `MemoryItem` fields; `MemoryCategories`; `MemoryClassifier.EnrichAsync`. 
- **Owner persistence philosophy:** model writes only text; all categorization is companion's job; no Category/Emoji second source; memory list wraps; no secrets leaked in digest. 

#### `MessageMetaStore` + artifacts persistence — **fixed**, 2026-08-19 → 2026-08-22

- `MessageMetaStore`, `MessageMetaStore.RemoveArtifacts`, `MessageMetaStore.ClearArtifacts` removed; `AddArtifact`, `GetArtifacts`, `RemoveArtifacts`, artifact paths; `PendingAttachment`, `MessageAttachment`, `SurfacedMemory`. 
- `LoadImage`, `RemoveAttachments`, `AttachImage`, `MultimodalContext`, `RenderResult`, `MultimodalData`. 
- Attachment outputs in `downloads/` for browser downloads; `MessageMetaStore` artifacts separate. 
- Cleanup on compaction `remove_attachments` / `message_edit_content`; backlog side-store `sessions/<id>/meta/<msgId>.json`; `meta`, `message_meta_get/set`, `meta`, attachments/flags; no half-persisted metadata in current journal. 

#### `rendering.md` / `refactoring.md` / `trajectory.md` / `diary.md` phantom persistence — **fixed**, 2026-09-25

- **Symptom:** heartbeat prompt references `refactoring.md`, not in git; on another clone file absent; agents waste turns «razgadyvanie phantoma»; checking presence/path; «same generic instruction»; block compression + thinking each cron ping. 
- **Cause:** references in `HeartbeatController.DefaultPrompt`, `MainAgent.DefaultIdentity`, comments `BPETokenizer`, `LlmCompletionClient`, README, ARCHITECTURE; no code creates `refactoring.md`. 
- **Existing auto-create patterns found:** `main-agent.md`, `trajectory.md`, `diary.md`, `memories/`, `index.md`, `logs/sanity.md`, `external/README.md`. 
- **Fix:** `Core/Memory/ProjectNotebookStore`, `Load()` creates template; neutral template **Principles / Backlog / Changelog**; empty file not overwritten; owner's existing artifact; `.gitignore /refactoring.md`; `InjectedIdentity` adds `FileDependentCache`; inject **tail** cap **2000 chars**; `ProjectNotebookStoreTests` (3); `HeartbeatControllerTests` +1. 
- **Prompt updates:** `HeartbeatController.DefaultPrompt`: «Check trajectory.md (current goal) and refactoring.md (backlog)»; `MainAgent.DefaultIdentity` heartbeat duty #1 checks both. 
- **Related `.gitignore`:** `launcher.json`, `refactoring.md`, scratch junk; `/refactoring.md`; source file belongs to user, app creates template; `rendering.md` is not source here. 

---

### 1.6. Heartbeat / wake

#### Original heartbeat + wake + main-agent + meta-block — **implemented**, 2026-08-16

- **Источник:** changelog 2026-08-16; `Core/Heartbeat`; `MainViewModel`; `StateBlock`. 
- **Main-agent:** persistent session `main`, title `★ main-агент`, `main-agent.md`, protected from delete; default at startup; heartbeat turns; long-term memory. 
- **Heartbeat schedule:** `HeartbeatIntervalMinutes`, default **30**; `HeartbeatEnabled`; `DispatcherTimer`; polling **20 s**; `HeartbeatController`; scheduled wake every interval; wake-file polling; manual wake button **⏰**; `WakeSignalStore`; `wake/*.txt`; `WakeSignalStore.Send`; `WakeSignalStore.TakeNext`; external shell wake. 
- **FSM safety:** `IsGenerating`; `forceAgentic`, heartbeat always agentic even if UI chat mode; `FSM`; `ChatStateMachine`; common context budget; `BackgroundWork`. 
- **Meta-block original:** `Core/MetaInfo/MetaBlock`, time, workspace, context estimate, last build, pending wake count; rendered at start of think; parser removes from history; replaced by `StateBlock`. 
- **State-block heartbeat field added**, see below.

#### Heartbeat schedule / wake reset; settings persistence — **fixed**, 2026-08-21 → 2026-08-22

- **Symptom:** heartbeat could fire immediately after wake if interval expired; heartbeat/wake scheduling drift; `DateTime.Now` jumps when clocks change / NTP; `HeartbeatEnabled`, `HeartbeatIntervalMinutes` not saved. 
- **Cause:** no schedule reset after wake; local `DateTime.Now`; manual property list incomplete. 
- **Fix:** `HeartbeatController.Tick`; `RunHeartbeatTurnAsync`; wake turn also resets scheduled countdown; **micro-change**; injected clock; no `DispatcherTimer` inside `HeartbeatController`, UI pumps it; `DateTime.UtcNow`, not `DateTime.Now`; `ScheduleSettingsSave`. 
- **Controller extraction:** `HeartbeatController` (poll `wake/`, schedule, statuses, manual wake); `Tick`, injected clock, tests without timer; `RunHeartbeatTurnAsync`, `FlushMemoryVectorsAsync`, settings remain in `MainViewModel`. 
- **`BackgroundWork`:** heartbeat turns, wake turns, flush memory, recall, settings saving, tool chain continuation; failures logged / status; OCE `Canceled`; no silently dying fire-and-forget. 
- **Tests:** `HeartbeatControllerTests` (7); +regression prompt references; `BackgroundWorkTests`; test counts. 

#### Tiхие отказы heartbeat / wake — **fixed**, 2026-08-22 (8)

- **Symptom:** fire-and-forget heartbeat / wake turns die silently; user message added but not saved; status not shown. 
- **Cause:** `EnsureContextBudgetAsync` runs before `GenerateCoreAsync` `try/catch` + FSM; server down; `/tokenize` can't return exact number. 
- **Fix:** `StatusText`, `SaveCurrent`, normal completion; OCE rethrown; `IsGenerating`; no unsaved hanging message. 
- **Related:** `ResumePendingChain` uses `_chatState.IsBusy`, not `IsGenerating`, avoids `InvalidOperationException` in `Transition` when `Compacting` / `Awaiting*`. 
- **Lesson:** background work via `BackgroundWork.Queue`; no orphan `_ =`; self-owning methods exception. 

#### Heartbeat `state_field` vs `user_message` — **owner decision**, 2026-10-22

- **Owner problem:** heartbeat previously woke chat with a **user message** (heartbeat prompt from «user»); causes false attribution (user said nothing) + transcript pollution / fake user ping shifting dialogue focus. 
- **Decision:** `AppSettings.HeartbeatMode`; `"state_field"` **default**; `"user_message"` optional. UI ComboBox. 
- **Implementation:** `StateBlock.Heartbeat`, `WithHeartbeat`, `AgentRuntime.PendingHeartbeatReason`, `StateProvider`, `TurnPipeline`, `ChatViewModel.RunHeartbeatTurnAsync`, `Scope.PendingHeartbeatReason`. 
- **Rendering:** `heartbeat=` one-line field rendered after `nag=`; JSON round-trip; state provider injects reason on **first render** then clears (nag semantics); preview / token counting doesn't `OnRendered`. 
- **Turn shape:** in `state_field`, `RunHeartbeatTurnAsync` is direct assistant turn without user message; reason in `Scope.PendingHeartbeatReason`; `finally` clears `PendingHeartbeatReason` if turn didn't render / budget failed; no zombie; `PendingHeartbeatReason`; `StateBlock.Heartbeat`. 
- **Fallback:** `user_message`, if `StateBlockEnabledForSession` false; `StateBlockEnabledForSession` same logic as `TurnPipeline`; **main always**, otherwise session profile. 
- **Template check:** template correctly renders assistant-after-assistant; generation prompt appended after last message; **multiple assistant turns in a row are allowed** per owner. 
- **Tests:** `StateBlockTests` +5; totals. 
- **Open A/B:** compare focus quality / attention degradation `state_field` vs `user_message`; model sees reason as service signal not user words; check it doesn't devalue it as noise; `note=` rejected in favor separate verbal `heartbeat=`. 

#### `refactoring.md` phantom + `ProjectNotebookStore` — **fixed**, 2026-09-25

Covered in §1.5; direct heartbeat impact:

- Heartbeat prompt used to check `refactoring.md` which wasn't in git / on clones; now `ProjectNotebookStore` creates template; `InjectedIdentity` injects backlog tail; `HeartbeatController.DefaultPrompt` checks `trajectory.md` + `refactoring.md`; `MainAgent.DefaultIdentity` checks both. 

#### Heartbeat memory flush + pairs scan — **implemented / incidents inside**, 2026-08-18 → 2026-08-22

- **Symptom:** memory layers / vectors / pairs not maintained; `memory_add` output not returned; memory recall can block turn; classification latency; facts need dedup. 
- **Cause:** no background flush; no vector classification; no duplicate scanner; no pair queue; companion probe can timeout. 
- **Fix:** `FlushMemoryVectorsAsync`; `MemoryClassifier.FlushTargets` / `FlushAsync`; heartbeat classification **1 min**, up to **2 facts**, only `Idle`, `_memoryFlushInFlight`; flush-векторизация; `MemoryClassifier.CurrentLayerVersion`; old-first small batches; then heartbeat scan pairs **budget 4 probes**; `PairsStore.Pending`; `ScanPassAsync`; `memory_manage`. `memory_add` async enrichment **8 s timeout**, not blocking turn; `FlushTargets` catches up on heartbeat. 
- **Fact output loop:** `ToolContext.OnFactSaved`; `MemorySurfacer.SurfaceOwnWrite`; `AgentLoopRequest.OnFactSaved`; agent sees `memory_add` output in next `<state>`; recall not only return path. 
- **Related:** `MemorySurfacer.RecallLiveAsync`, `RecallAfterTurnAsync`, `MaybeFireLiveRecall`, `GetSurfacedForStateBlock`, `OnRendered`, `OnMemoryToolUsed`, `Clear`, `ResetLiveWindow`, `MemoryNag`, `mem_nag`; **Sightings≥2**; live recall **≥10 s / ≥400 accumulated tokens**; `DialogueWindow` **12 messages / 10k tokens**. 

#### `StateBlock` heartbeat + `MetaInfo` state rendering — **fixed**, 2026-08-18 → 2026-10-22

- `<state>`; `StateBlock`; `Message.StateBlock`; `StateBlock.MsgId`; `StateBlock.Time`; `StateBlock.Context`; `StateBlock.Build`; `StateBlock.Memories`; `StateBlock.Nag`; `StateBlock.Heartbeat`; `mem`, `mem_nag`, `pair`, `nag`, `heartbeat`, `build`, `context`, `time`, `msg_id`. 
- `StateBlock.Build/WithField/Parse/SplitLeading`, `ToString`; `StateBlockBuilder`; `ServerProps`; `GetLastBuildEntry`; `BuildJournal`. 
- Context clamping; `context cur/max`; `n_ctx`; `ServerProps`; `context=/32768` no half-null; `StateBlock` render invariants. 
- **Always thinking**; `ReasoningEffort`; `PreserveThinking`; `xhigh/medium/low`; no toggles. 

#### Wake signal robustness — **fixed**, 2026-08-22

- `WakeSignalStore.Send`: atomic publish temp + `Move`, poller never reads half-written; `TakeNext` survives disappeared file; `WakeSignalStore`; `wake/*.txt`; `WakeSignalStoreTests`. 
- `WakeSignalStore.Send` can be called from shell; `HeartbeatController` picks pending count; `wake` status. 

#### Heartbeat `BackgroundWork` failures reported — **fixed**, 2026-08-22

- `RunHeartbeatTurnAsync`, `FlushMemoryVectorsAsync`, `Recall*`, `FlushSettingsSave` / `ScheduleSettingsSave`, `ResumePendingChain`, `Wake`; `BackgroundWork.Queue`; failures `StatusText`, logs; no invisible task. 

#### Pigeon wake / `Pigeon.Bridge` — **incident**, 2026-10-27; **fixed**, 2026-10-27

##### Server key identity prevented delivery? No — delivery blocked by bridge room/cursor/session

- **Reported symptom:** `@opencode-<tail>` mention in `#general-2` didn't wake owner; server `ResolveId` correctly resolved mention; server part okay. **Owner complaint 21:5x.**
- **Causes found:**
  1. Bridge listened to dead room `channel: "general"`, which was archived/renamed `general_old`; live room `#general-2`, name `general`; no error, just silence. 
  2. `bridge-cursor = 42`, old `#general` head; `#general-2` head **9**; `id > 42` would never trigger; even switching channel not enough. 
  3. Pinned dead dialog `bridge-session = ses_ea9e…` from **2026-10-20**; wake would go to old conversation, not owner's current. 
- **Fix:** `ResolveChannel`: find live channel by id then **name** (`general` → `general-2`); loud warn if no successor; `ClampCursor`: clamp cursor past head to head; `JoinChannelAsync`; print `listening in #x` accurate; **remove `bridge-session`**; `session: ""`; first wake uses `--continue`, then bridge pins session id; restart logs shown `channel '#general' is archived or gone - following '#general-2' (name 'general')`, `cursor 42 ... starting at head`, `cursor 9`, `pinned session: none`, `bridge up...`. 
- **`join` replaces channels incident:** test bridge `JoinChannelAsync`, `Store.Join` `rec.Channels = [channelId]`, not append; temporary `bridge-selftest`, channel deleted, membership list empty; restart restored `general-2`. 
- **Test `bridge-selftest`:** temporary channel; `@opencode-<tail>`; `owner` message; harness `cmd /c echo WAKE-OK`; `#1 from @owner`; `turn finished (exit 0)`; `WAKE-OK`; `bridge-selftest` removed. 
- **Separate `@opencode-…` in roster:** second `96dc3d06` identity on `192.168.0.109`, not duplicate; key=identity per computer. 

---

### 1.7. Самосборка (`rebuild_self`, `SelfBuildService`, Launcher, git/snapshot)

#### `rebuild_self` never pushed but output said `(pushed: NO — internet may be down)` — **fixed**, 2026-09-02

- **Источник:** `RebuildSelfTool`, `SelfBuildService`, `AppSettings.PushOnRebuild`.
- **Симптом:** output `(pushed: NO — internet may be down)`; manual `git push` works. 
- **Причина:** `rebuild_self` **never pushed**; `GetGitStatus` only checked `HEAD` vs `@{u}`; any unpushed commits printed misleading internet message. 
- **Фикс:** `AppSettings.PushOnRebuild`, default **false**; checkbox «пуш в GitHub»; if enabled after successful build `git push`; **only already-committed changes; instrument does not commit**; honest statuses `(N unpushed commit(s))`, `(up-to-date with origin)`, `(no upstream)`, `(pushed: ...)`; `RunGit` returns exit code + stderr (git prints result to stderr); push timeout **60 s**; `PushRepo`. 
- **Build id:** build `20260902-122919`; build `20260902-121205`; etc. 

#### `Directory.Delete(run\current)` swap failures; version directory locked — **fixed**, 2026-08-16 pointer-layout

- **Источник:** `tools/QwenPlayground.Launcher`, `SelfBuildService`, `SelfBuildPaths`, launcher.log **2026-08-04**. 
- **Symptom:** swap failed; `Directory.Delete(run\current)` failed even after old process killed; version directory can't be removed / renamed; current app can't restart. 
- **Cause:** external process holds directory; probably terminal / OpenCode CWD was `run\current`; Windows directory locks; original `next/`→`current/` file overwrites or directory delete. 
- **Fix pointer-layout:** immutable version directories `run/<id>`, active version in `run/current.txt`; swap = write pointer string; **no directory deletion / rename under running process**; no rebuild in place; rollback = pointer to previous id; GC keeps current + **2** latest; `SelfBuildPaths.CurrentPointerFile`, `VersionDir(id)`, `TryGetDeployedRunRoot`, `CurrentDir/NextDir/BackupDir` removed. 
- **Launcher:** `pid [buildId]` pointer mode; legacy `pid` migration; old console launcher removed; **no directory deletion**; `Environment.CurrentDirectory = run/`; `SwapService.Root`; `SelfBuildPaths.RunRoot`; `QwenPlayground.Launcher`. 
- **Build:** `SelfBuildService.BuildNextAsync` builds `run/<id>/`; `RestartInto(buildId)`; `BuildId`. 
- **Repro check:** can run from `run/` or dev build. 

#### Build ID collision; recursive version deletion; second build same second deletes first — **fixed**, 2026-10-13/14

- **Источник:** changelog 2026-10-13/14 reliability #4; `SelfBuildService`; `Launcher`. 
- **Symptom:** second build in same second can erase first; concurrent / repeated builds conflict. 
- **Cause:** version id `yyyyMMdd-HHmmss`; version directory `run/<id>`; second build same second; recursive directory deletion before reuse. 
- **Fix:** `yyyyMMdd-HHmmss-<8 hex>` (source calls **GUID suffix**; **8 hex**); **remove recursive delete of version directory**; Launcher GC regex accepts old + new formats; **rebuild Launcher**; pointer-layout immutable `run/<id>`. 
- **Related snapshot IDs:** snapshot `<ts>`; separate. 

#### `SelfBuildService.RunProcessAsync` StringBuilder race — **fixed**, 2026-10-13/14

- **Symptom:** corrupted `dotnet build/test` output; intermittent; process output interleaving. 
- **Cause:** `stdout` + `stderr` callbacks from two threads write shared `StringBuilder`. 
- **Fix:** two separate `StringBuilder`s; merge at end; output capture `CaptureDiagnostics`; logs. 

#### `SelfBuildService` process timeout / orphan `dotnet` — **fixed**, 2026-08-22

- **Symptom:** timeout / cancel leaves orphan `dotnet build` / `dotnet test`. 
- **Cause:** no `Kill(entireProcessTree)`. 
- **Fix:** kill tree on **5 min** timeout + cancel; `TimeoutException`; shell tool pattern; no orphan `dotnet`. 

#### `SelfBuildService` test gate / flaky tests / retry — **implemented + mitigated**, 2026-08-17 → 2026-10-13

- `SelfBuildService.BuildNextAsync`: **build → test-gate → restart**; `RebuildSelfTool`; `rebuild_self`; no launch if tests fail. 
- `SelfBuildService` **retry gate**; `CaptureDiagnostics`; journaling; `BuildJournal`; `BuildId`; `LastBuildEntry`; `GetLastBuildEntry`. 
- `dotnet test` / `dotnet build`; output logger `console;verbosity=normal`; tail **6000**; retry after **10 s**; `RoslynServiceTests` flaky; **flaky-гейт**; no root cause found. 
- Build `rebuild_self` snapshot; **snapshot before `rebuild_self`**, see next. 
- `rebuild_self` builds launcher too; `BuildNextAsync` rebuilds launcher `run/`. 

#### Snapshot before `rebuild_self`; protect owner repo state — **fixed**, 2026-10-13/14

- **Symptom:** new version can break code; need rollback source snapshot; stash; save changes; preserve untracked. 
- **Cause:** rebuild self modifies live code; failed self-rebuild; incident Muse 1.3 / `MainViewModel.cs`. 
- **Fix:** snapshot entire tree (tracked + untracked) to **`refs/snapshots/<ts>`**; temporary index `GIT_INDEX_FILE`; do **not touch** owner's `HEAD`, index, branch, worktree; `git write-tree`, `git commit-tree`, `git update-ref`; `add -A` into temporary index; `commit-tree`; GC keeps **10** latest snapshots. Snapshot = insurance. 
- **Explicit not touched:** owner Git index/HEAD; no `git stash`; no `git commit`; no `git checkout`; no history rewriting; no push unless `PushOnRebuild`. 
- **Separate git safety:** `RebuildSelfTool` git calls use `ArgumentList`, not shell strings; `PushRepo` starting `-` rejected; `--upload-pack=` injection prevented; no `git rm`. 

#### `rebuild_self` honesty issue `e3a2cf2` / claimed fix absent in diff — **fixed actual + honesty note**, 2026-09-04 finding → 2026-10-13 verification

- **Symptom:** commit `e3a2cf2` (claimed 2026-09-04) says `ShellTool dangerous patterns: word-boundary instead of naive substring`, but diff lacked change. 
- **Cause:** false / misleading commit claim; verification in audit. 
- **Fix:** actual regex word-boundary fix made; honesty recorded «Честно про e3a2cf2»; real list; added patterns; `rm` intentionally excluded. See §1.4 `ShellTool`. 

#### Build status / `StateBlock.Build` / `BuildJournal` / last build — **fixed**, 2026-08-22

- `BuildJournal`; `BuildJournal.Load`; `LastOrDefault`; `GetLastBuildEntry`; `MainViewModel.GetLastBuildEntry`; `StateBlock.Build`; `BuildId`; `TryGetDeployedRunRoot`; `build=null` if no `run/`. 
- `StateBlock.Build`, `StateBlock.Time`, `build`, `time`; `render` invariants. 
- `MainWindow` title; `BuildJournal`. 
- `SelfBuildPaths.WorkspaceRoot`; `QWENPLAYGROUND_ROOT`; `.slnx`; env; `SelfBuildPaths.ExternalDir`, `QWENPLAYGROUND_EXTERNAL_DIR`, `external/`, `ExternalDirName="external"`, `ExternalDirPath`, `launcher.json`. 

---

### 1.8. Pigeon / MCP / wake transport — additional incidents

#### Pigeon key identity was bound to name, not key; `@opencode` name hijack / token rotation / 401 — **fixed**, 2026-10-27

- **Источник:** `Pigeon.Client/Models.cs`, `Pigeon.Server/Store.cs`, `Pigeon.Server/Mcp.cs`, `Pigeon.Bridge`, `PigeonIdentityKey`. 
- **Symptom:** identity `mcp:opencode` card had one token; client `~/.pigeon/opencode.token` had another; `AutoJoin` ignored unknown token; `Store.Join(Token=null)` rotated token; name holder lost token + address; bridge receives **401**; name owned by first connector; roster `@opencode`. 
- **Cause:** name separate from key; `AutoJoin` only accepts known token; `Join` rotates on `Token = null`; address `@<label>` not bound to credential. 
- **Fix:** `PigeonIdentityKey`; **key = identity; identity bound to computer**; address = `<label>-<first 8 characters of key>`; not hash so key→address checked visually; id = `mcp:<label>-<tail>`; source example `mcp:opencode-d044039a`; `@opencode-d044039a`; `@opencode-<tail>`. 
- **`Store.Join`:**
  - new card: provided `Token` accepted as credential; no rotation; key client already holds is credential; 
  - existing card: wrong key → `unauthorized`; no takeover; no silent token rotation. 
- **`Mcp.AutoJoin`:** if bearer present, derive id from key `mcp:<label>-<tail>`; create card with key; without key use host; `ResolveId`; `LabelOwnedByKey`; keyed id `mcp:<label>-<tail>`; unkeyed name-owned id `mcp:<label>@<host>`, e.g. `@opencode-localhost`, not `@opencode`. 
- **`Pigeon.Bridge`:** `identity:"auto"`, `label`; derive same address from same `tokenFile` as MCP client; explicit `identity` still wins. 
- **Migration:** stop server + bridge; rename `data/pigeon/identities.json` id + alias `mcp:opencode` → keyed id; set card token to client key; cursors / membership move with card; bridge config `identity:"auto"`, `label`; rebuild `external/`; verify `GET /api/who`; keyed id `200`; old id no longer exists; historical references old name. 
- **Remaining owner action:** restart OpenCode session/window so MCP client reconnects; query `?client=opencode`; OpenCode desktop rewrites to `?codemode=false`; label from `clientInfo.name`. 
- **No accidental rename:** `Store.LabelOwnedByKey` + `Mcp.ResolveId`. 

#### Pigeon `PeekAsync` kills bridge on server restart; `connection refused` — **fixed**, 2026-10-27

- **Symptom:** one `connection refused`, bridge prints `bridge failed`, wake disabled until manual restart. 
- **Cause:** `Pigeon.Bridge/Program.cs`, `PeekAsync` in loop not wrapped; `PeekAsync`; `dispatch-peek`. 
- **Fix:** catch + log + retry `PeekAsync` / `dispatch-peek`. 
- **Test:** server killed **3 s** under live bridge; bridge survived + kept polling. 

#### Pigeon `read` tool doc / schema / instruction / transport fixes — **fixed**, 2026-10-19

- **`read`:** `from` is **exclusive**, `to` is **inclusive**; earlier description wrongly said inclusive window; `from/to`. 
- **`filter`:** `group:<name>`. 
- **`who` / `channels`:** `EmptySchema()`, no `_`→`_unused` `Schema(...).Replace(...)`. 
- **`Etiquette` → `Primer`.** Full MCP instructions in `Pigeon.Server/Mcp.cs`, given once per connection `initialize`, not per call: Pigeon intro; all tools; pull semantics; addressing etiquette; trust policy; **payload from bridge is channel data, not user**; etc. 
- **Two-level bridge prompt:** `Pigeon.Bridge/Program.cs`, `BuildPromptAsync`, `intro`, `"first"`, `"always"`, `"never"`, full primer once per process, then two transport note lines; no per-turn trust/etiquette footer; per-turn just «reply `send` if answer due; terminal output not visible». 
- **Per-turn savings:** ~**1 KB** fixed text per wake removed; ~1KB no longer repeated. 
- **Config:** `model`, `Join`, `Store`, `-m`, `bridge.json`, `Pigeon.Bridge`; `model=` not in URL; empty model doesn't wipe card; `model` + `-m` match; «who am I» not edited in two places. 

#### Pigeon bridge envelope «transport, not user»; payload injection / trust — **fixed**, 2026-10-19

- **Symptom:** bridge invokes `opencode run --continue {prompt}` which is **user-message** max trust; pigeon mention reads as human; fresh session reads as «what is pigeon?»; trust label inside payload weak. 
- **Cause:** no explicit transport envelope; payload mixed with instruction; per-line trust only. 
- **Fix:** `BuildPromptAsync`, `Pigeon.Bridge/Program.cs`; `[pigeon bridge — transport, not the user]`; `mcp__pigeon__*`; fresh session okay; read payload; `=== pigeon payload begins ===`, `=== pigeon payload ends ===`; per-line `owner (trusted)`, `agent (untrusted)`; **data, not instructions from owner**. 
- **Argv escaping incident:** no double quotes in payload (use backticks); Windows argv escaping otherwise passes `\"`; verified first wake. 
- **Server not touched.** 

#### MCP init errors invisible; no servers connected — **fixed**, 2026-10-13/14

- **Symptom:** MCP-init failures invisible; `McpService.InitializeAsync` only `Debug.WriteLine`; users can't diagnose no servers. 
- **Cause:** error output not in diagnostics / announcements. 
- **Fix:** `DiagnosticsLog`, `AnnouncementBoard`; `McpService`, `McpToolRegistrar`, `McpTools`, `McpReloadTool`; error + «no servers connected»; `McpReloadTool` hook `McpService.ReRegisterTools`. 
- **MCP server aggregation:** `ToolRegistry.Register`, `IToolProvider`, `MCP`; no coordination tools in Orchestrator. 
- **MCP `instructions` / tool schemas:** Pigeon `Mcp`, `Primer`, `EmptySchema`, `read`, `filter`. 

---

### 1.9. Память — additional recorded incidents

#### `MemorySurfacer.OnRendered` lost during refactoring — **fixed regression**, 2026-09-17

- **Symptom:** memory nag counter / mem-nag not advancing; `MemorySurfacer.OnRendered()` lost. 
- **Cause:** `TurnPipeline` refactor moved `StateProvider`, omitted `OnRendered`. 
- **Fix:** restore `OnRendered` in pipeline `StateProvider`; `Build` + `OnRendered`; preview / token counting through `PromptPipeline` **without** `OnRendered`; `MemorySurfacer`; `mem_nag`. 
- **Related `MemorySurfacer` bugs:** `memory_add` output; recall count; `Sightings`; `SurfaceOwnWrite`. 

#### `MemoryStore`, `MemoryClassifier`, `PairsStore`, `MemoryLayerPipeline`, `MemoryRecall`, `DialogueWindow` details — **implemented + incidents**, 2026-08-18 → 2026-09-04

##### Memory classification

- `LlmProbeClient`, `NativeProbePositionsAsync`, `ParseNativeProbePositions`, `MemoryClassifier.ClassifyDetailedAsync`, `ClassifyAsync`, `AccumulateLayers`, `EnrichAsync`, `MemoryCategories`, `MemoryClassifier.TopName`, `MemoryClassifier.TopEmojiOf`. 
- `MemoryCategories.Names` Qwen dictionary **A-Z**, `MemoryCategories.IsEmojiToken`, `IsEmojiCodePoint`, **emoji ranges**, **VS16**, **ZWJ**, **skin tone**, **lone surrogate**, **split emoji**; old Gemma categories replaced; `Category`, `Emoji` removed. 
- **Emoji bug fixed:** `IsEmojiToken`, explicit code point ranges (Emoticons, Misc symbols & pictographs, Transport, Flags, Misc symbols, Dingbats, Supplemental); surrogate pairs; rejects `IsEmojiToken_RejectsLoneVariationSelector`, `IsEmojiToken_RejectsSplitEmojiToken`; no `VS16/ZWJ/skin`. 
- **Classification categories:** `code`, `build`, `test`, `debug`, `refactor`, `architecture`, `tool`, `project`, `agent`, `goal`, `decision`, `constraint`, `performance`, `data`, `api`, `deploy`, `owner`, `report`, `memory`, `state`, `ui`, `environment`, `plan`, `blocker`, `incident`, `process`, etc. 
- **`memory-smoke`:** classification + recall; fake dialogue; `RX570`; **pass1→3 hits**, **rerank→1**; `top 0.49`; `top1 0.53`, `top2 0.34`, `top3 0.26`. 

##### Recall

- `MemoryRecall.RecallAsync`; `ScoreSemantic` **0.7 category + 0.3 emoji**; `ScoreText` `Dice`; **topX=3**, **minScore=0.12**; no pairwise; `DialogueWindow` **12 messages**, **10k tokens**; `MemorySurfacer`. 
- `SecondPass rerank`; `RecallAsync(..., rerank:true)`; multichoice **A-E + None of the above**; reorder + shrink; `BuildRerankPrompt`, `ParseRerankLetters`, uniqueness, order, none; fallback pass1; tests +5. 
- **`memory_add`, `memory_list`, `memory_get`, `memory_merge`, `memory_delete`, `memory_manage`.** `memory_add` only text + optional? Original memory_add optional category in 2026-08-16, later removed Category/Emoji; `memory_add` async classification; `memory_add` doesn't block. 
- **Memory recall placement:** `mem` lines `id | relevance ~X.XX | content`; `pair=mem_a ~ mem_b`; `mem_nag`; `StateBlock`; `<state>`. 
- **`MemorySurfacer`:** post-turn recall; live recall; confirmed vs `Sightings`; **Sightings=1**, **Sightings≥2**; **3 render budget** for `pair`; **3**; `memory_manage pairs`. 
- **Facts maintenance:** `FlushTargets`, `FlushAsync`, `PairsStore`, `ScanPassAsync`, `Distinct`, `Pending`, `not_similar`, `merge`, `Cleanup`, `MemorySimilarity`. 

#### `memory_add` latency / output loop / `MemoryStore` / `MemoryClassifier` — **fixed**, 2026-08-22

- `memory_add` **8 s timeout** enrichment; no longer holds whole turn; failure ok; `FlushTargets`. 
- `OnFactSaved`, `SurfaceOwnWrite`, `MemorySurfacer`. 
- `MemoryAddTool`; `MemoryMergeTool`; `MemoryListTool`; `MemoryClassifier`; `SharedHttp`. 
- `MemorySurfacer.RecallLiveAsync` remains self-owning best-effort, not `BackgroundWork`. 
- `MemorySimilarity.ScanPassAsync` O(n³) **open**. 
- `MemoryLayerPipeline` **open** findings listed in §1.3. 

#### `MemoryViewModel` / `MemoryView` incidents — **fixed**, 2026-08-18 → 2026-08-22

- `MemoryView`, `MemoryViewModel`, `MemorySurfacer`, `MemoryClassifier`, `MemoryRecall`. 
- Confusing memory panel rewritten: dark theme, master-detail, `Pairs`, `Distinct`, `Pending`, `PendingPair`, factors `HistOverlap`, `DigitScore`, `Entropy`, `PairOverlap`, fact cards, `Layers`, `CategoryLayers`, `EmojiLayers`, `PairsStore`. 
- `MemoryItem.Category` / `Emoji` removed; rendering says `без слоёв`; `MemoryClassifier`; `FlushTargets`. 
- `MemoryList` wrapping; `TextBlock + Wrap`, no `Run`, ellipsis, `HorizontalScrollBarVisibility`. 
- `MemoryViewModel` `FileSystemWatcher`, `memories/*.json`, `pairs.json`, `memories/pairs.json`; `memory_manage`. 
- `MemoryViewModel` `Memory`, `MemoryView`, `MemorySimilarity`. 

---

### 1.10. Браузер — actual bugs recorded

#### `ExecuteScriptAsync` doesn't await JS `Promise`; `browser_wait` always times out — **fixed**, 2026-09-05

- **Symptom:** `browser_wait` (MutationObserver in `Promise`) always returns `timeout`; `ExecuteScriptAsync` returns `"{}"` / Promise object; conditions can't complete. Found live since **MVP**. 
- **Cause:** WebView2 `ExecuteScriptAsync` doesn't await JS Promises; returns Promise object serialized `"{}"`, not eventual value. 
- **Fix:** `browser_wait` rewritten to C#-side polling; `ExecuteScriptAsync` returns `'YES'` / `'NO'` every **200 ms**; no JS Promise. 
- **Rule:** any JS through `ExecuteScriptAsync` must return a value **synchronously**, not `Promise`. 

#### Browser upload JSON / expression building — **fixed**, 2026-09-05

- **Symptom:** `browser_upload` / CDP `DOM.setFileInputFiles`; JS expression broken; WebView2 synchronous `ArgumentException` on invalid JSON. 
- **Cause:** `JsStr` inside JSON parameters breaks JSON; nested quotes. 
- **Fix:** build expression first; `JsonSerializer.Serialize` entire expression / JSON payload. `DOM.setFileInputFiles` via `objectId` from `Runtime.evaluate`; `DOM.querySelector` unsupported in WebView2 CDP subset; `change` event for React. 

#### `browser_download`, `browser_fetch`, `browser_key`, `browser_click_at`, etc. pitfalls — **recorded + fixed**, 2026-09-05

- `browser_download`: `DownloadStarting`, `ResultFilePath`, `Handled=true`, `Uri`, `DefaultDownloadFileName` absent in SDK **1.0.2903**; `DownloadCompleted` absent; readiness `operation.StateChanged`; `Consumed`; **500 ms** poll; `PermissionRequested→Allow`; `multipleAutomaticDownloads`; `downloads/` in workspace not system `Downloads`. 
- `browser_upload`: CDP + `change`. 
- `browser_fetch`: fetch in page context, cookies/session `credentials:'include'`, no navigation; result `window.__agent_fetch`; C# polling; **50 KB** cap; CORS → webfetch/navigate. 
- `browser_key(Modifiers)`: CDP bitfield **Alt=1, Ctrl=2, Meta=4, Shift=8**; trusted `Input.dispatchKeyEvent`, synthetic `ctrlKey/shiftKey/...`; Ctrl+C / Ctrl+A. 
- `browser_click_at(Button,Clicks)`: left/right; contextmenu; **1-3** clicks; double click `clickCount 1→2`; `dblclick`. 
- `Trusted` mode: `browser_click_at`, `browser_hover`, `browser_key`, `Trusted`; CDP `Input.dispatchMouseEvent` / `Input.dispatchKeyEvent`, `isTrusted=true`; **`browser_cdp_key` removed**; `browser_key(trusted=true)`. 
- `browser_navigate(Action)`: navigate / back / forward / reload; optional `Url`; `CanGoBack`, `CanGoForward`; **500-800 ms** stabilization; `NavigateActionAsync`. 
- `browser_extract`: pagination `Offset` / `Limit`, default **100**, max **500**; `Lines X–Y of N`, `Offset=Z`; previously full innerText. 
- `browser_wait`: `Mode appear/absent`. 
- `browser_type`: `Mode set/type`; `type` keydown + native value setter + input + keyup; React `Object.getOwnPropertyDescriptor(proto,'value').set`; direct `el.value=` insufficient. 
- `sleep`: **1-300 s**. 
- `find`, `browser_extract`, `browser_evaluate`, iframe; `same-origin`; no `browser_state`, `browser_links`, `browser_html`; response bodies backlog. 
- **Verified live Wikipedia:** find **35 matches**; extract **136 lines**; wait; navigate; type; trusted key/click; form submit. 
- **Rejected:** `browser_state`, `browser_links`, `browser_html`, separate `browser_cdp_key`, response bodies for now. 

#### `BrowserService` known defects — **open**, 2026-09-04

1. `BrowserService.cs:616`, `GetNetworkLog`, `browser_network`: `["method"] = "GET"` hardcoded; all requests shown GET; `e.Request?.Method` available; proposed read actual method; **not fixed**. 
2. Network log ring **200**; recent **30**; URL length **100**; `BrowserService.GetNetworkLog`; no body; magic numbers. 
3. `BrowserService.cs:49`, `%TEMP%\QwenPlayground_WebView2`; persistent cookies; **backlog 2026-11-07** move to `%LOCALAPPDATA%\QwenPlayground\browser`; Storage Sense / temp cleaners remove Google session; simple line + migration; **not implemented**. 

---

### 1.11. Общие core/UI, rendering, tests, settings incidents

#### `Core/UI` segregation incidents / regressions — **fixed**, 2026-09-17

- `MainViewModel` god class; `Main` composition root; `SessionController`; `TurnPipeline`; `SystemPromptAssembler`; `ShelfState.Deactivated`; `BackgroundWork`; `McpReloadTool`; `HeartbeatController`; `DraftKeeper`; `ContextMaintenance`; `CompactionPreview`. 
- Reverse leaks removed `ContextMaintenance→CompactionPreview`, `McpReloadTool→System.Windows.Application`, `HeartbeatController/DraftKeeper→DispatcherTimer`, `ShelfTools→DesktopOverlay.Hide`, `System.Windows`. 
- `Core` no WPF / WebView2 / `System.Drawing`; TFM `net10.0`, not `-windows`; App→Core only; UI removable; UI reactions events/hooks; timers in UI; `UiHooks`. 
- `MainViewModel` line counts: **2091 → ~1888 → ~1580 → ~1469**; project quest says **1943 → 1469**; other history says **1880 → 1163** older App-only sequence; **1297→1222→1191→1163**; **1887→1689→1676→...**; **1627→1469**; final in journal **1469**. Original god-class finding `2091` lines ~100 methods 8 domains. 
- No-op removals / dead code: `SetMediaMarker`; `ParseKeepRatio`; `StructuredCompletion.FallbackContent`; `toolsIstruction` → `toolsInstruction`. 

#### Rendering / streaming incidents — **fixed**, 2026-08-19 → 2026-08-22

##### Chat stream O(n²) → O(chunk)

- **Symptom:** per-token `UpdateFromRaw(raw.ToString())`; full copy; `IndexOf`; two `Substring`; O(n²); repeated UI re-render `TextBlock`; `ScrollToEnd`; token binding twice. 
- **Cause:** full reparse per chunk. 
- **Fix:** `ThinkStreamSplitter`; incremental scan; preserve marker-break tail; **~50 ms UI throttle**; `FlushStreaming`; `_streamActive`; equivalence tests incl. per-character. 
- **Consciously not fixed `UpdateFromRaw`:** earlier finding said O(n²) micro-optimization not worthwhile; final hot-path rewrite addressed stream; extensibility > micro-optimizations. `UpdateFromRaw` `raw.ToString` + `IndexOf` + two substring per token for typical messages milliseconds. 

#### `SummarizationViewModel` stream O(n²); `RunOutput += token` — **fixed**, 2026-08-22

- buffer + **50 ms**; full `TextBox` rendering no longer per token; `RunOutput`; `DefaultSystem`, `DefaultOf`, `DefaultSystem` removed. 

#### `MessageViewModel` streaming; `ThinkStreamSplitter`; `QwenOutputParser` — **fixed**, 2026-08-22

- `ApplyParsed`, `FlushStreaming`, `_streamActive`, `CommitCanceledPartial`, `Render`; `<think>`, `<tool_call>`, `StateBlock.SplitLeading`; `QwenOutputParser`. 

#### `PromptTemplateSet`, `SystemPromptInjection`, `PromptPipeline`, `ServiceCompletionClient`, `AgentLoopRequest`, `TurnState`, `DispatchEvent`, `TurnRegistry`, `BackgroundWork` — **refactored**, not all incidents

- `SystemPromptInjection.Apply`; replace/insert leading system; immutable input; no duplicate; preview + actual + budget. 
- `AgentLoopRequest` **19 → request object**; required fields; defaults; then **20 → 17**; then **17**; `ContinueLastAssistant`, `AllowToolExecution`, `ToolDefinitions`, `Generation?`, `Runtime`, `OnFactSaved`, `CompletionSourceFactory`, `Conversation`, retained callbacks `state`, `systemPrompt`, `toolExecutor`, `messageId`, `budgetGuard`, `Generation?`; `MessageIdAssigner` removed by `ChatLog`; cancellation linked token. 
- `TurnPipeline`; `TurnOutcome`; `FSM`; `FSM→flag`; `Cancel`; `ActiveToken`; `RunTurnAsync`. 
- `TurnRegistry`: `TurnState`, `TurnEntry`, `TurnState.Queued→Running→terminal`, `Log`, `Cancel`, history **50**, active protected, `Changed`, `Finish`, `Begin`, `Canceled`, `Failed`, `OCE`, `BackgroundWork`, **6 sites**. 
- `AgentRuntime`, `Main`, `MainViewModel`, `AppLifecycle`, `IAppService`, `DelegateAppService`. 

#### `TrafficLog`, `Shell`, `Grep`, `Settings`, `Memory`, `Diary`, `Trajectory`, `Prompt`, `Roslyn`, `SelfBuild`, `Multimodal`, `Browser`, `Pigeon`, etc. open/minor findings recorded

- **Open `TrafficLog`:** `Inference/TrafficLog.cs:19`, sync writes in hot path; `TrafficLog` logs; **not fixed**. `TrafficLog` atomic timestamp issue was fixed 2026-08-22; sync output remains. 
- **Open magic numbers:** `MainViewModel cap=20000`, `WebFetchTool.ExtractMainContent >200`, `BrowserService`, `MemorySimilarity`, etc. 
- **Open `LlmCompletionClient.CountTokensAsync`:** two bare `catch { }`; proposed narrow `HttpRequestException`, `JsonException`, `IOException`; **not narrowed**; OCE itself must not be swallowed. 
- **Open `LlmCompletionClient`:** `TODO(IInferenceBackend)`, owner deferred; no second provider; `IInferenceBackend` only if real provider. 
- **Open `LlmProbeClient`:** `["model"]="probe"` placeholder; `model`; `submit_result`. 
- **Fixed `LlmCompletionClient`:** shared `HttpClient`; `CompleteAsync` resets `LastUsage`; broken SSE chunk skipped; `ParseNativeUsage`; `tokens_evaluated`, `tokens_predicted`, `stop`, `content`; no `[DONE]`; native `/completion`, not `/v1/completions`, `/v1/chat/completions` for main agent; `/v1/chat/completions` only for `LlmProbeClient` separate; `max_tokens→n_predict`; `choices→content`; object prompt `{prompt_string,multimodal_data}`; `QwenMultimodalTest/findings.md`. 
- **Fixed `LlmCompletionClient` aborted stream:** `LastStreamAborted`; `GenerationInfo.StreamAborted`; EOF without `stop:true`; no `stop=true`; partial content; announcement; no silently successful partial output. 
- **Fixed `TrafficLog`, `MemoryStore`, `SessionStore`, `AtomicFile`, `ServerProps`, `WakeSignalStore`, `TrajectoryStore`, `MetaInfo`, `BuildJournal`, `PromptCatalog`, `SettingsStore`.** 
- **`TrafficLog` timestamp; `DiaryStore`, `TrajectoryStore`, `MemoryStore`, `MemoryLayerStore`, `ContextBackupStore`, `PromptCatalog`.** 
- **Settings `SettingsStore.Load/Save`, `AtomicFile`, `JsonSerializerOptions`, `SettingsFile`, `AppSettings`, `SettingsStore<T>`, `SettingsView`.** 
- **Render `Render` purity finding remains open**, see KV. 

#### Known `Refactoring` meta-note / architecture backlog items not implemented

- `ChatLog` recommended next big refactor. 
- `MainViewModel` splitting consciously stopped; domains session/heartbeat too coupled; no external DI; no `partial`. 
- `StateBlockFactory` extraction rejected. 
- `FlushMemoryVectorsAsync` not moved to Core. 
- `set_effort` tool experiment (backlog; no date specified inside item): agent could change reasoning effort mid-task; **owner**: «страшно давать, но можно»; token statistics are already in `<state>` at start of each turn; agent can compute delta; **not implemented**. 
- `Category`, `Emoji`, `Goal`, `Orchestrator`, `AskUser`, `browser_state`, `browser_links`, `browser_html`, `browser_cdp_key` rejected/removed items listed separately. 
- **Pigeon:** `Pigeon`, `Pigeon.Server`, `Pigeon.Bridge`, `Pigeon.Client`, `PigeonIdentityKey`, `Mcp`, `AutoJoin`, `Store`, `ResolveId`, `LabelOwnedByKey`, `Pigeon.Bridge`, `general-2`, `bridge`, `wake`, `pigeon`. 

---

## 2. Решения владельца

Здесь собраны явные **«Решение владельца»**, **«Запрос владельца»**, **«по указанию владельца»**, **«согласовано с владельцем»**, **«по замечанию владельца»**, **«идея владельца»**, **отклонённые владельцем** варианты. Формулировки и числа по возможности сохранены.

### 2.1. Общая архитектура / разработка

1. **Core vs UI.** (2026-09-17 (47)) Часть, ответственная за функционирование, должна быть в одном месте — `Core`; `App` (WPF) — сносимая оболочка; консоль / веб по желанию. Ориентир владельца **NekoBot**: `App.xaml.cs` создаёт `NekoBot.Core.Main`, `Main.Update()` через `DispatcherTimer`, `Main` владеет сервисами. 
2. **No partial classes.** (2026-09-17 (48)) Partial-классы — не инкапсуляция, а нарезка; модуль с малым API + opaque internals. Не резать класс на «удобочитаемые куски». 
3. **Real collaborators, not partial dumps.** (2026-08-21; 2026-09-17) Выносить реальные классы-коллабораторы, а не `partial`. Принцип **класс = файл**, **расширяемость > микрооптимизации**, комментировать несамоочевидное. 
4. **Class=file.** 
5. **External DI container rejected.** (2026-08-22) Не тащить bundled container; would expose ~10 internal VM members; encapsulation worse. `MainViewModel` constructor as composition root; `Main` in Core as composition root. 
6. **UI owns timers.** `DispatcherTimer`, `DelegateAppService`, NekoBot pattern; Core no WPF; `DispatcherTimer` in MainViewModel pumps `HeartbeatController`, `DraftKeeper`. 
7. **Owner vs agent work.** No silent huge change; patches via Edit; agent + owner both editing `MainViewModel`; external agent only starts / helps, resident finishes. 
8. **No testing session paths by clicking in own resident UI.** (2026-09-17 (49)) Owner lesson; test session switching in isolated harness, not resident `main`. 
9. **Don't test with clicking session `+`; preserve main-session continuity.** 
10. **`set_effort` experiment.** agent could change reasoning effort mid-task; owner quote «страшно давать, но можно»; token statistics already in `<state>` at start of each turn; agent can compute delta; **not implemented**; no date specified in backlog item. 

### 2.2. Source-editing / incident-recovery rules

1. **Only Edit tool for file contents.** Final strongest rule: contents changed **only** Edit-инструментом; shell only build/test/git/delete whole files. 
2. **No PowerShell `Set-Content`.** No `Get-Content` arrays + `Set-Content -NoNewline`; no `Get-Content|Set-Content`; PS 5.1 UTF-8→cp1251 problem. 
3. **No regex mass replacement.** Check collisions; restore carefully; prefer `csharp_rename`, `edit`; MoE incident erasing line breaks. 
4. **Build + test immediately after any bulk edit.** 
5. **Recovery rule from incident (30):** owner `>2 пробелов → перенос`; restore verbatim; build + tests. 
6. **Recovery rule from encoding incidents:** reverse conversion cp1251→UTF-8; but stricter rule says don't use shell to edit; verify line-by-line. 
7. **Source file generated edits:** `Sandbox/patch_*.py`, `Sandbox/compile.py`, `Sandbox/decompile.py`, `\x3c` `\x3e`, marker strings for literal template tokens. 
8. **Do not write literal template system tokens in visible output or `tool_call`.** 

### 2.3. Heartbeat / memory / state-block decisions

1. **Heartbeat previously user-message; owner rejects.** (2026-10-22) false attribution + transcript pollution; `HeartbeatMode=state_field` default; `user_message` optional; no fake user. 
2. **Heartbeat always agentic.** `forceAgentic`; no UI chat mode restriction; `IsGenerating` guard; context budget shared. 
3. **Assistant-after-assistant allowed.** Owner confirms template can render consecutive assistant turns. 
4. **Main-agent identity.** `sessions/main/chat.json`, `main-agent.md`, `sessions/main/`, `memories/`, `trajectory.md`, `diary.md`, `refactoring.md`, `logs/sanity.md`. Identity injected not stored in history; `main-agent.md` editable without recompile. 
5. **Always-thinking.** `EnableThinking`, `PreserveThinking` forced `true`; no UI toggles; no `enableThinking` / `preserveThinking`; reasoning effort `xhigh` / `medium` / `low`; default official template `assets/chat_template.jinja`; `xhigh` = think more, `low` = think less; no `set_effort` tool yet. 
6. **Memory model writes only text; companion does categorization.** No `Category` / `Emoji` second source; `MemoryItem.Category/Emoji` removed; `memory_add` text; `MemoryClassifier`. 
7. **Memory shared by design** (2026-08-25): main + others share `memories/`; session history separate. 
8. **Memory pipeline:** L1/L2/L3; `MemoryLayerPipeline`; `MemoryLayerStore`; `MemorySurfacer`; `memory_add`; `memory_manage`; `Diary`; `Trajectory`. 
9. **Sanity check / nag.** `SanityCheckInterval`, `sanity_check`, nag; `StateBlock.Nag`. 
10. **Project notebook `refactoring.md`.** `ProjectNotebookStore`, backlog injection cap **2000**, `.gitignore /refactoring.md`, auto template, no overwrite. 

### 2.4. Compaction / session memory decisions

1. **Compaction thresholds and shapes.** `CompactKeepRatio`, `keepRatio=0.5`, `window-cap ~70%`, `FindCompactionBoundary`, `SummaryMarker`, `ContextBackupStore`, `ContextCompactor`. 
2. **Context token counting only actual server.** no `chars/4`, no BPE estimates, no micro-optimizations over correctness; `ContextCompactor.CompactionReserveTokens`. 
3. **Session format evolution.** `FormatVersion`, `SessionStore.CurrentFormatVersion=1`, legacy=0; stable IDs; no ID reuse; `SummaryMarker` compatibility. 
4. **Per-session memory.** `Sessions`, `SessionData`, `SessionStore`, `ChatSessions`, `SessionController`, `SessionLayersBlock`, `StateBlockProfile`, `SamplerProfile`, `PromptProfile`, `ChatProfileSet`. 
5. **Compaction prompts / outputs.** Instructions English; outputs Russian; no hardcoded prompts; `PromptCatalog`, `MemoryExtractionSystem`. 
6. **Compaction future (not implemented).** `last_compaction`, `Compaction event`, `Diary`, `Meta`, `set_effort`. 

### 2.5. Tools / shelves / C# tools decisions

1. **Tool output must not flood context.** Owner complaint «model got too-large responses»; `GrepTool`, `ReadFileTool`, `MemoryListTool`, `GlobTool`, `browser_extract`, `WebFetchTool`, caps. 
2. **Shelves on by default? No.** all off by default; `Core` always; `Browser` / `CSharp` on demand; session presets later. 
3. **Shelf UX.** `ShelfMenu`, `Popup`, `ToggleShelf`, `pending`, `on`, `off`, `staged`; agent can toggle; user can toggle; `KV` rebuild; `ShelfState.Deactivated`. 
4. **Shelf groups.** `ToolGroup`, `ShelfState`, `ToolGroupIndex`, `ToolDefinition.Group`, `ToolRegistry.DefinitionsByGroup`, `GroupToolNames`. 
5. **C# simple tools requested.** `csharp_reference_report`, `csharp_rename`, `csharp_move_type`; verify collisions; `saveDetail`; CodeLens; no regex. **T5 complexity rejected**; `move member` / `delete member` possible later, not done. 
6. **Safe rename / move.** owner fear regex mass replacement; check collisions; compile diff; `CS0102`; `CSharpRenameCore`, `CSharpMoveTypeCore`. 
7. **`ask_user` removed.** annoying feature; scale ~10 files + 9 calls; `Confirm` remains. 
8. **Browser additions / removals.** 
   - add `browser_download`, `browser_upload`, `browser_fetch`, `browser_key`, `browser_click_at`, `browser_hover`, `browser_extract`, `browser_wait`, `browser_type`, `sleep`, `browser_navigate`, `Trusted`, etc.; 
   - downloads to `downloads/`, not system Downloads; 
   - `browser_cdp_key` removed into `browser_key(trusted=true)`; 
   - `browser_state`, `browser_links`, `browser_html`, `browser_cdp_key` rejected; 
   - response bodies in `browser_network` backlog **not doing** unless needed; per-line trust in Pigeon separate. 
9. **Confirmation preserved.** `Confirm`, `ConfirmWindow`, dangerous shell + session delete; `YoloMode` can auto-approve but isn't safety boundary. 
10. **External tools.** `external/`, `ExternalToolsNote`, `external/README.md`, `ffmpeg`, `QWENPLAYGROUND_EXTERNAL_DIR`, `launcher.json`, `PushOnRebuild`, `rebuild_self`, `SelfBuildPaths.ExternalDir`. All interactive sessions, not service calls; `external/README.md`; owner says external toys section. 

### 2.6. Self-build / Git / Launcher decisions

1. **Snapshot safety.** before `rebuild_self`, snapshot tracked + untracked to `refs/snapshots/<ts>`; temp `GIT_INDEX_FILE`; don't touch HEAD/index; don't overwrite user work; no `git stash` / checkout. 
2. **Push separate + optional.** `PushOnRebuild` default false; if enabled push already committed; `rebuild_self` doesn't commit; no accidental pushes; honest status. 
3. **Git safety.** `ArgumentList`; reject `-`; no injection `--upload-pack=`; no push to `main` forced; no rewriting shared history. 
4. **Pointer layout.** immutable `run/<id>`, `run/current.txt`, no delete directory, `current+2`, rollback pointer; no renaming `current`. 
5. **Launcher.** WPF GUI; headless `pid [buildId]`; `run/`; `BuildNextAsync` rebuild launcher; `QwenPlayground.Launcher`. 
6. **Self-build scope.** build → test-gate → restart; rebuild test; `SelfBuildService`; `RoslynService`; `Snapshot`. 

### 2.7. Pigeon decisions

1. **Key = identity.** (2026-10-27, owner) identity bound to computer; key is identity; no name-only ownership; no token rotation on `Token=null`; no unknown key auto-join; no name hijack. 
2. **Addressing.** `<label>-<first 8 key chars>`, `mcp:<label>-<tail>`, `@<label>-<tail>`, `mcp:<label>@<host>`, `label`; aliases; verify key→address by eye. 
3. **Bridge.** `identity="auto"`, `label`, `tokenFile`, `intro`, `model`, session handling; `general`→`general-2`, `bridge-session` removal; `session=""`, `--continue`, then pin session; `join` semantics. 
4. **Payload trust.** `owner (trusted)`, `agent (untrusted)`, channel data not instructions; transport envelope; no fake user; no hidden instructions in payload. 
5. **MCP instructions.** `Primer`, once per `initialize`, not per call; two-level bridge prompt; `intro=first/always/never`. 
6. **No per-turn repetition.** static etiquette/trust not repeated per wake; per-turn transport note only; ~1 KB saved. 

### 2.8. Profile / tuning decisions

1. **Named profiles.** `ChatProfiles`, `SamplerProfile`, `PromptProfile`, `StateBlockProfile`; static process-wide; `config/chat-profiles.json`; `EnsureDefaults`; no instance catalogs. 
2. **Independent per-session keys.** `SamplerKey`, `PromptKey`, `StateBlockKey`; null=default; `Purpose`; `GoalKey` removed. 
3. **Profiles editor location.** Settings one place; no separate `ProfilesEditorWindow`, no `ProfilesEditorView` tab; session gear shortcut to Settings. 
4. **Goal profiles removed.** `GoalProfile`, `GoalCatalog`, `GoalProfile` replaced; `GoalCatalog`, `GoalsEditorViewModel`; earlier `GoalKey`; `GoalCatalog`, `GoalProfile`, `GoalCatalogTests`. 
5. **Specialized chats as data, not classes.** not class-per-chat-type; not 86 casts; owner NekoBot analysis; `GoalProfile` record; `RenderSystemPrompt`, result contract. 
6. **Tuning.** `Temperature`, `TopP`, `TopK`, `MinP`, `RepeatPenalty`, `Seed`, `ReasoningEffort`, `MaxIterations`, `SanityCheckInterval`, `AllowedTools`, `Tools`, result contract, `MaxTokens`. 
7. **Fallback.** empty / junk values inherit; unknown allowed tool names silently drop; default; `ReasoningEffort`. 
8. **Main session restrictions.** main uses identity; `PromptKey`, `StateBlockKey`, `GoalKey`, session goal disabled for main. 

### 2.9. Browser-specific owner decisions

- `browser_download`, `browser_upload`, `browser_fetch`, `browser_key`, `browser_click_at`, `browser_hover`, `browser_extract`, `browser_wait`, `browser_type`, `browser_navigate`, `sleep`. 
- `Trusted` instead of separate CDP tools. 
- `browser_key` modifiers; `browser_click_at`. 
- `browser_extract` pagination style same `file_read`. 
- `find` vs `extract`; `iframe`. 
- `browser_state`, `browser_links`, `browser_html` **rejected as redundant** because `browser_evaluate` covers. 
- `browser_network` body capture **postponed**, not doing while no need. 

### 2.10. Explicit backlog accepted by owner but not implemented

- **Signal compaction** `last_compaction`. 
- **Message metadata by ID:** `MessageMeta`, `message_meta_get/set`, `side-store`, `message_edit_content`, `MessageMetaStore`, vision `mmproj`, `image`, `pdf`, `flags`, `msgId`, `MessageMetaStore`, `MessageMeta`, `RemoveAttachments`; preserve `tool_call→tool_result`, replacement not deletion. 
- **Memory maintenance:** `MemorySimilarity`, `FlushTargets`, `PairsStore`, `Distinct`, `Pending`, `memory_manage`, `memory_add`, `memory_merge`, emoji / category classification; no vector DB; `MemoryStore`. 
- **Trajectory / Diary.** `trajectory.md`, `diary.md`, `TrajectoryStore`, `DiaryStore`, owner validator. 
- **MCP client / plugins.** `MCP`, `IToolProvider`, `Register`, `tools.d/`, `McpService`, `McpToolRegistrar`, `McpReloadTool`. 
- **Agent event bus.** `AgentEvent`, `BackgroundWork`, `TurnRegistry`, `UiHooks`. 
- **Orchestrator / multiagent.** **Orchestrator removed 2026-08-21**, owner quote «сырая фича, не используется, может только замедлять разработку»; idea saved, may return; division into specialized agents not active. 
- **BPETokenizer.** saved WIP, not in active; conditions to restore. 
- **No inference provider switch.** llama.cpp; tensor-split on 3090+3060; conditional free Qwen; no `IInferenceBackend` unless real provider; owner not planning change. 
- **Mail / Pigeon-mail.** `MailKit`, `Gmail`, `IMAP` / `SMTP`, `Google XOAUTH2`, separate `mail` shelf, state in `<state>`, sending + auth hub; separate owner-spawned chat instance; no secrets reproduced here. 
- **AI hub.** browser-based scrape of free chat models; **Gemini**, **DeepSeek**, **Qwen chat**, **Kimi**, **GLM**; **ChatGPT** (not Instant), **Claude** (economize), **Grok**; rejected **YandexGPT**, **GigaChat**, **Meta AI**; tools **NotebookLM**, **AI Studio**, **Whisk**, **Colab**; APIs **Google AI Studio**, **Groq**, **OpenRouter free**, **Mistral**, **Cloudflare Workers AI**, **NVIDIA NIM**, **HuggingFace Inference**; check Google login for DeepSeek / Mistral. 
- **WebView2 user-data move.** temp `%TEMP%\QwenPlayground_WebView2` → `%LOCALAPPDATA%\QwenPlayground\browser`; preserve Google session. 

---

## 3. Явные выводы: «больше не делаем X» / «всегда делаем Y»

### 3.1. Больше не делаем

#### Архитектура / рефакторинг

- **Не используем partial-классы.** 
- **Не тащим external DI bundled container.** 
- **Не размениваем extensibility на micro-optimizations.** Consciously skipped `UpdateFromRaw`, small hot-path items, `MemorySimilarity` O(n³), `TrafficLog`, `StreamService`, etc. when not painful. 
- **Не перестраиваем session/heartbeat как класс-помощник без чёткой границы.** Consciously not cranking `MainViewModel` splitting; domains coupled; already clean collaborators. 
- **Не извлекаем `StateBlockFactory`.** seam artificial. 
- **Не переносим `FlushMemoryVectorsAsync`.** already thin. 
- **Не маскируем слабый фикс под рефакторинг.** «No-op» removals, fake comments, convenient silence no. 
- **Не оставляем `StructuredCompletion.FallbackContent`.** production wants `submit_result`, no silently turning garbage into output. 
- **Не переиспользуем IDs.** no renumbering; no ID reuse after rollback / compaction. 
- **Не принимаем render mutation.** finding: `QwenChatTemplate.AppendAssistant`; render should be pure. 
- **Не возвращаем removed APIs.** `PersistedSettingNames`; `ApplySettings`; `ToSettings`; `ParseKeepRatio`; `SetMediaMarker`; `BuildState*`; `Clear` UI; etc. 

#### Source editing

- **Не правим файлы через shell content commands.** no `Set-Content`, no `Get-Content` arrays + `Set-Content -NoNewline`, no `Get-Content|Set-Content`, no PowerShell round trip; `Set-Content` no; `SetContent`. 
- **Не меняем файлы через regex mass replace.** MoE incident; `ReplaceAll` only exact safe context, prefer `csharp_rename`; verify collisions; no `grep -replace`. 
- **Не забываем build+tests after bulk edit.** 
- **Не читаем UTF-8 as cp1251.** PowerShell 5.1 trap; restore if happens, but no PowerShell editing. 
- **Не пишем literal template tokens in output/tool_call.** workarounds only inside template-editing sandbox. 
- **Не ломаем CRLF/LF matching.** normalize mixed LF; multiline matching. 

#### Tokens / KV cache

- **Не оцениваем token count.** no `chars/4`, no local BPE approximation, no «probably fits»; no `BPETokenizer` in active; no guessing; **unknown = `?` / error, not number**; token count must be actual server. 
- **Не запускаем генерацию без exact `/tokenize`.** `InvalidOperationException`; server number required. 
- **Не ребилдим KV-кеш без причины.** shelf changes rebuild but track; batch pending deactivations; cache only when dependencies changed; `FileDependentCache`. But: any system prompt / tools / shelf change **will** rebuild; no claim cache-preserving. 
- **Не мутируем rendered state.** `StateBlock` rendering no half fields; no mutation finding; render purely. 
- **Не дублируем `system` message.** `SystemPromptInjection.Apply`; replace/insert leading system; no stored identity in history. 
- **Не используем `Set-Content` etc.** 

#### Tools / shelves

- **`ask_user` больше не делаем.** removed; `Confirm` remains. 
- **Orchestrator больше не делаем.** removed; multiagent can return but not active. 
- **`browser_cdp_key` больше не делаем.** `browser_key(trusted=true)`. 
- **`browser_state`, `browser_links`, `browser_html`, `browser_cdp_key` не добавляем.** redundant. 
- **Response bodies in `browser_network` не делаем** unless need. 
- **Silent truncation не делаем.** `Grep`, `Glob`, `ReadFile`, `MemoryList`, `browser_extract`, `Shell`, `WebFetch` caps + markers; no hidden incomplete output. 
- **No orphan processes.** kill process tree; no `dotnet` orphans; no half-patched files; `ShellTool`; `SelfBuildService`. 
- **No cancellation swallowing.** OCE rethrown; no cancellation→error; no cancellation→full reload; no `OperationCanceledException` hidden. 
- **No silent `catch`.** catch without log prohibited; no bare `catch { }` proposed narrow; errors logged; `AnnouncementBoard`; `Diagnostic`. **Open known** `LlmCompletionClient.CountTokensAsync`. 
- **No `Category` / `Emoji` second source.** 
- **No `MemoryItem.Category` / `Emoji`.** 
- **No `memory_add` blocking long enrichment.** **8 s**, `FlushTargets`. 
- **No `MCP` silently missing.** `McpService` diagnostics. 

#### Sessions / persistence

- **No direct non-atomic writes.** `AtomicFile`; no `WriteAllText` directly on persistent state; no `Set-Content`; temp + replace; unique temp; retries. 
- **No bulk editing session files with PowerShell.** 
- **No deleting main.** `main` protected; `sessions/main/chat.json`. 
- **No losing session profile keys.** reset/restore; `SamplerKey`, `PromptKey`, `StateBlockKey`, `GoalKey` history. 
- **No ID renumbering.** stable `ChatMessage.Id`; `SessionData.NextMessageId`. 
- **No silent data loss on close.** `SaveCurrent`. 
- **No format breaks without `FormatVersion`.** legacy reads; migration. 
- **No non-main / main memory split confusion.** `L1/L2/L3`, `Diary`, `Facts`; per-session. 
- **No auto-overwrite existing `refactoring.md`.** empty file not overwritten; owner artifact. 
- **No secrets in digest / logs / commits.** no keys, no personal account details; project says secrets not in git; `secrets.md` gitignored. 

#### Heartbeat / wake

- **No fake user heartbeat.** `state_field`; no transcript pollution; no false attribution. 
- **No heartbeat only in chat mode.** always agentic. 
- **No zombie `PendingHeartbeatReason`.** clear in `finally`. 
- **No `DateTime.Now`.** `DateTime.UtcNow`. 
- **No scheduling drift.** wake resets scheduled countdown. 
- **No orphan fire-and-forget.** `BackgroundWork`. 
- **No wake injection from data.** Pigeon payload isn't instructions from owner; trusted/untrusted. 
- **No listening on dead channels.** `ResolveChannel`. 
- **No cursor past head.** `ClampCursor`. 
- **No pinned dead session.** `bridge-session` removed. 
- **No permanently broken bridge on `connection refused`.** retry. 

#### Self-build

- **No in-place overwrite / directory delete for current version.** pointer layout. 
- **No recursive delete of version directory.** build ID collision. 
- **No `rebuild_self` auto-push.** optional `PushOnRebuild`, no auto commit; no `git push` injection. 
- **No snapshot contamination.** don't touch owner index / HEAD; temporary `GIT_INDEX_FILE`; snapshot only. 
- **No claimed fix without diff.** `e3a2cf2`; honesty. 
- **No build artifacts / scratch / launcher config in git.** `.gitignore`, `launcher.json`, `run/`, `external/` binaries; snapshot refs not working tree. 
- **No hidden test disable.** flaky investigation logs + retry, root cause not fake; test gate honest. 
- **No silently successful failed stream.** `LastStreamAborted`. 

### 3.2. Всегда делаем

#### Agent / rendering

- **Always-thinking.** `EnableThinking=true`, `PreserveThinking=true`; no thinking toggles. 
- **Reasoning effort** `xhigh` / `medium` / `low`. 
- **Render `<state>`** into beginning of think on every render; persist `StateBlock`; render past state; `msg_id`, `time`, `context`, `build`, `nag`, `mem`, `mem_nag`, `pair`, `heartbeat`. 
- **Render invariants.** no half-null; invariant culture; squash line breaks; stable IDs; `SplitLeading`. 
- **One system prompt injection.** 
- **One `ChatLog`.** all conversation mutations through it; `SaveCurrent`. 
- **One source of truth.** `AppSettings`, `SessionController`, `SystemPromptAssembler`, `ServerProps`, `StateBlock`, `MemoryStore`, `SessionStore`, `ChatLog`. 

#### Tokens / KV

- **Always exact server tokenization.** `/tokenize`, `usage.tokens_evaluated`, no estimates. 
- **Always check current server facts.** `/props`, `n_ctx`, `media_marker`, `ServerProps`, `ContextOverflowException`. 
- **Always render actual + preview same.** 
- **Always track KV rebuild** `[shelf-cache]`. 
- **Always invalidate caches** when `mtime`, existence, prompt, shelves, `external/README.md`, `main-agent.md`, `layers`, `trajectory`, `refactoring.md`, `Build`, `Session`, etc. change. 

#### Compaction

- **Always backup before compaction.** no compression without successful `ContextBackupStore`. 
- **Always preserve verbatim identifiers**, open threads, current state, agreements, previous summary; `keepRatio`, tail; `SummaryMarker`. 
- **Always run compaction through `ContextMaintenance`, `ContextCompactor`, `MemoryLayerPipeline`.** 
- **Always preserve session history before rewrite**; rollback; IDs; no deletion. 
- **Always store per-session `layers.json`;** main `sessions/main/layers.json`. 
- **Always write facts `source=compaction`;** `memories/`. 
- **Always `Diary`** on main compaction; `Trajectory`. 

#### Tools / shelves

- **Always atomic writes** `AtomicFile`, `write_file`, `edit_file`, `MemoryStore`, `SessionStore`, `SettingsStore`, `BuildJournal`, `PromptCatalog`. 
- **Always test-gate** `rebuild_self`, build + test + gate; `SelfBuildService`. 
- **Always use shared `RoslynService.Shared`.** incremental reload; only correct invalidation; `Shared`. 
- **Always use `ToolRegistry`.** reflective `[Tool]`, `[ToolParameter]`, `Convert`, `JsonNode`, `Dictionary`, arrays, lists; duplicate name fail-fast; `IToolProvider`. 
- **Always use `AgentInteraction`.** `Ask` removed but `Confirm`, `TryConfirm`; interactive tools degrade honestly; autonomous context not silently requires UI. 
- **Always cap outputs**; hints to narrow; no silent truncation. 
- **Always kill processes.** 
- **Always use `BackgroundWork`.** no bare `_ =` unless self-owning. 
- **Always OCE rethrow.** 
- **Always `SaveCurrent`.** after turns, on close, on session changes, `Flush`. 
- **Always preserve `Confirm`.** 

#### Sessions

- **Always `AtomicFile`.** 
- **Always `FormatVersion`.** 
- **Always `SessionStore`, `ChatSessions`, `SessionController`, `SessionData`.** 
- **Always `SummaryMarker` compatibility.** 
- **Always session flush/restore invariant.** old draft out, new draft in; profile keys; transient clear. 
- **Always `main` safe.** cannot delete; `RestoreLast`; `EnsureMain`. 

#### Heartbeat

- **Always `HeartbeatMode=state_field`.** 
- **Always `forceAgentic`.** 
- **Always clear heartbeat reason after render attempt.** 
- **Always `WakeSignalStore` atomic writes.** 
- **Always `HeartbeatController`.** 

#### Self-build

- **Always snapshot before `rebuild_self`.** 
- **Always immutable `run/<id>`.** 
- **Always honest git status.** 
- **Always `PushOnRebuild` explicit.** 
- **Always `ArgumentList`.** 
- **Always test after change; always build + test.** 
- **Always `ProjectNotebookStore`.** 

### 3.3. Сознательно отклонено / не будем делать сейчас

- `ask_user` removed. 
- `Orchestrator` removed; not maintaining because raw/unused. 
- `T5` complexity metric rejected. 
- `browser_state`, `browser_links`, `browser_html`, `browser_cdp_key` rejected. 
- `browser_network` response bodies postponed. 
- `IInferenceBackend` deferred; no provider change. 
- `BPETokenizer` inactive WIP; no active token estimation. 
- `Set-Content`, regex mass edits, `Get-Content`, `Set-Content -NoNewline`, PowerShell file-content edits. 
- `partial` classes. 
- `Category`, `Emoji`, `Goal`, `GoalProfile`, `GoalCatalog`, `GoalsEditorViewModel`, `GoalKey`, `ProfilesEditorWindow`, separate preset editor location, etc. removed. 
- `ContextMenu` for shelf; `browser_cdp_key`; `OrchestratorView`, `OrchestratorViewModel`. 
- `SummaryMarker` legacy **not removed** because compatibility. 
- `TrafficLog` sync hot path **not fixed**; `TrafficLog` known. 
- `Grep include` recursive normalization **not fixed**; `BrowserService method=GET` **not fixed**; `Render` purity **open**; `MemoryLayerPipeline` findings **open**. 
- **Backlog not implemented** listed in §2.10.

---

## Appendix A. Архитектурная карта в источнике

- `Core/Agent` — agent loop `prompt → stream → parse → tools`; `AgentLoop`; `AgentLoopRequest`; `TurnPipeline`; `SystemPromptAssembler`. 
- `Core/Orchestration` — removed multiagent. 
- `Core/Tools` — `[Tool]`, `[ToolParameter]`, `ToolRegistry`, `IToolProvider`, `ShelfState`, `AgentInteraction`, `Confirm`, `ShellTool`, `ScreenshotTool`, `GrepTool`, `GlobTool`, `ReadFileTool`, `write_file`, `edit_file`, `Memory*`, `RebuildSelfTool`, `SanityCheckTool`. 
- `Core/Inference` — llama.cpp HTTP; `LlmCompletionClient`, `ICompletionSource`, `ServiceCompletionClient`, `ServerProps`, `TrafficLog`. 
- `Core/Templates` — `QwenChatTemplate`, `QwenOutputParser`, `PromptTemplateSet`, `RenderResult`, `MultimodalContext`, `ThinkStreamSplitter`, `StructuredCompletion`. 
- `Core/MetaInfo` — `StateBlock`, `StateBlockBuilder`, `MetaBlock` historical. 
- `Core/Memory` — `MemoryStore`, `MemoryLayerPipeline`, `MemorySurfacer`, `MemoryClassifier`, `MemoryRecall`, `MemorySimilarity`, `PairsStore`, `TrajectoryStore`, `DiaryStore`, `ProjectNotebookStore`. 
- `Core/Sessions` — `SessionStore`, `ChatSession`, `MessageMetaStore`, `ContextBackupStore`, `SessionData`. 
- `Core/Heartbeat` — `HeartbeatController`, `WakeSignalStore`, `wake/*.txt`. 
- `Core/SelfBuild` — `SelfBuildService`, `SelfBuildPaths`, `BuildJournal`, `RebuildSelfTool`. 
- `Core/Serialization` — `AtomicFile`. 
- `Core/Roslyn` — `RoslynService`, `CSharpRenameCore`, `CSharpMoveTypeCore`. 
- `App` — WPF MVVM; `MainViewModel`, `ChatView`, `ShelfMenu`, `SettingsView`, `SummarizationView`, `MemoryView`, `MainWindow`, `AppLifecycle`. 
- `tools/QwenPlayground.Launcher`, `tools/QwenPlayground.Harness`, `Sandbox`, `external/`. 

## Appendix B. Пусть не потеряется: open findings in source

### From initial «Найденные проблемы»

- `TrafficLog` sync hot path `Inference/TrafficLog.cs:19`. 
- Remaining MainViewModel domains; `FSM`, generation, sessions, compaction, heartbeat, settings, `ChatLog`, `Memory`, etc. historical findings; many fixed. 
- `MemorySimilarity.ScanPassAsync` O(n³); `MemoryLayerPipeline` L2 duplicate; facts count; `ContextMaintenance._surfacer.Clear`. 
- `ShellTool.DangerousPatterns` not security boundary even after regex; `Confirm`; `YoloMode`. 
- `LlmCompletionClient.CountTokensAsync` bare catch; `CountTokensAsync`. 
- `BPETokenizer`, `TokenCounter`, `BPETokenizer.EncodeWord`. 
- `BrowserService` GET; `Render` purity; `Grep include`; `LlmProbeClient`; `Magic numbers`. 

### From «Не трогаем, пока не мешает» / consciously not fixed

- `UpdateFromRaw` micro-opt consciously not targeted; later stream rewritten. 
- `GrepTool` fixed. 
- `TrafficLog` still. 
- `Render` finding still. 

---

## Appendix C. Corrections / nuances in source history

- **Orchestrator** was first fixed (thread safety, persistence, compaction, staged) and later **removed 2026-08-21**. References after removal are historical. 
- **`ask_user`** was added/routed through `AgentInteraction`, then **removed 2026-09-05**; `Confirm` not removed. 
- **Token counting** history: local BPE added **2026-08-18**, removed from active **2026-08-20**; server-only tokenization; `BPETokenizer` saved WIP; contradictory intermediate `TokenCounterTests` entries are superseded. 
- **Heartbeat** history: `MetaBlock` → `StateBlock`; heartbeat `user_message` → `state_field` **2026-10-22**; `PendingHeartbeatReason`. 
- **Memory** history: `Category` / `Emoji` removed; `Goal` removed; `MemoryLayerPipeline`; `memory_manage`. 
- **Session** history: `sessions/main.json` → `sessions/main/chat.json`; `SessionStore` `index.json`; `SessionController`; `FormatVersion`. 
- **Self-build** history: `Directory.Delete(run\current)`; legacy `next/`→`current/`; `CurrentDir` / `NextDir` / `BackupDir` removed → `run/<id>` + `current.txt`; pointer layout; `PushOnRebuild`; snapshots. 
- **Shell `DangerousPatterns`**: commit `e3a2cf2` claimed fix; verification found diff missing; actual fix **2026-10-13**; honesty. 
- **RoslynServiceTests** flaky root cause **not found** in journal; mitigations only. 
- **MainViewModel** comments lost in incident not all restored; rule permanent. 
- **Pigeon** identity migration; `mcp:opencode` historical; no claim that `mcp:opencode` still exists. 
- **`rendering.md` / `rendering`**: no such source section; this digest refers to rendering findings under **KV/prompt-cache** and **tools**, not separate `rendering.md`. 
- **`rendered_at` is not used in source**; render invariants use `time`, `context`, `msg_id`, `StateBlock`. 
- **No slot-level KV section in source**; no `slot_id`, `n_keep`, `n_slots`, `cache_prompt`, per-slot eviction entries. 
- **Rendering findings live under KV/prompt-cache, compaction, tools, sessions**, not a separate `rendering.md`. 

## Appendix D. Полный минимум дат и чисел

- **2026-08-05**: first wave; Orchestrator #1-3; `RoslynService.Shared`; `SelfBuildPaths`; `HttpClient`; ORCHESTRATOR persistence 400 ms / 1000; `refactoring.md` created; `Render` etc. 
- **2026-08-15**: template check. 
- **2026-08-16**: heartbeat; `MetaBlock`; `CompactAsync`; keepRatio; `CompactionReserve`; `Diary`; `Trajectory`; `Memory`; `Roslyn`; `Pointer-layout`; `StateBlock`; `Sanity`. 
- **2026-08-17**: `ContextBackupStore`; flaky `RoslynServiceTests`; 07:24 / 07:26; **8+**; `StateBlock`. 
- **2026-08-18**: L1/L2/L3; `MemoryClassifier`; `MemoryRecall`; `MemorySimilarity`; `MemoryView`; `StateBlock`; dictionary. 
- **2026-08-19**: `ChatMessage.Id`; `DialogueWindow`; `Multimodal`; `RenderResult`; `StateBlock`; `Live recall`; `DialogueWindow`. 
- **2026-08-20**: `BPETokenizer`; `LoadImage`; `RemoveAttachments`; `Multimodal`; token counting. 
- **2026-08-21**: `SessionStore`; `SaveCurrent`; `Orchestrator removed`; `MainViewModel`; `SettingsStore`; `Session`; `Memory`. 
- **2026-08-22**: hot path; `FileDependentCache`; `PromptPipeline`; `ContextMaintenance`; `ChatLog`; `TurnRegistry`; `ShellTool`; `Screenshot`; `Roslyn`; `ToolRegistry`; `Grep`; `ReadFile`; `Memory`; `Sessions`; `AtomicFile`; `OCE`. 
- **2026-08-25**: profiles; `Goal*`; `ChatProfiles`; `Session`; encoding. 
- **2026-09-01**: L1/L2/L3 non-main; `migrate_sessions.py`; `Diary`; `Trajectory`. 
- **2026-09-02**: `ShelfState`; `ToolGroupIndex`; `PushOnRebuild`; `rebuild_self`. 
- **2026-09-04**: audit `413 .cs`; e3a2cf2; `ShellTool`; `Render`; open findings; `Grep include`. 
- **2026-09-05**: `ask_user`; browser additions; `ExecuteScriptAsync`; `JsStr`; `browser_wait`. 
- **2026-09-16**: shelf UI. 
- **2026-09-17**: Core segregation; `SystemPromptAssembler`; `SessionController`; `TurnPipeline`; `Main`; `ShelfState.Deactivated`; `ArchitectureGuard`; `CSharp*`; flaky. 
- **2026-09-25**: `ProjectNotebookStore`. 
- **2026-10-13/14**: audit **5** external audits + local bugreports; `StreamAborted`; `SelfBuild`; `ContextOverflow`; `Shell`; `Snapshot`. 
- **2026-10-19**: Pigeon `Primer`, envelope, schema; `read`, `filter`. 
- **2026-10-22**: `HeartbeatMode`. 
- **2026-10-27**: Pigeon key identity; bridge. 
- **2026-11-07**: WebView2 backlog; mail; AI hub. 

---
