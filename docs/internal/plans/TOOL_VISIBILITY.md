# TOOL VISIBILITY — вывод тулзов в чат: читаемые карточки, живые консоли, панель процессов

> Статус: **реализовано** (волны 1, 3, 4, 5 ✅ 2026-12-10, см. «Статус
> реализации»; волна 2 передана в MULTIMODAL.md волну 0 — не делать дважды).
> Решения обсуждения с владельцем:
> - вызов и результат НЕ сшиваем в одну карточку (параллельные вызовы +
>   стилизация каждого типа отдельно);
> - результат читаем целиком: превью + «развернуть» + ридер + копирование;
> - подсветка провалов; кликабельные attachment'ы; малый задел под картинки
>   (бинарный пайплайн) — мультимодальность отдельным проходом;
> - длительность тулза персистится (вывод тулза — неизменяемый факт);
> - живые консоли: shell (разовый) + PTY + detach — принцип «ни одного
>   чёрного ящика»;
> - панель «Процессы» в workspace-ноде (вариант A); пины процессов — отказ;
> - группировка длинных ходов — отказ (чат — журнал работы, агент автономнен);
> - человеческий pty_send из UI — бэклог (интерактивное управление, не
>   наблюдение);
> - мультимодальность (content parts, скриншоты юзера, «глаза» модели) —
>   отдельный проход после этого плана.

## Проблема

Сейчас тулзы в чате видны плохо, а их исполнение — почти совсем:

1. **Вызов** (`MessageView.razor:90-103`): `→ {имя}` + аргументы в `<pre>`.
   В summary нет ни аргументов, ни статуса, ни результата.
2. **Результат** (`MessageView.razor:24-36`): отдельный пузырь
   `← результат (call_abc123)` — тупой ID, связи с вызовом нет (сопоставлять
   глазами), ошибки (`Error: ...`, `(отменено)`, `exit 1`) выглядят ровно так
   же, как успех. Контент — `<pre>` max-height 240px, целиком не прочитать.
3. **Живой статус** (`AgentChat.razor:196-205`, `Workspace.razor:301-307`):
   только `→ {имя} выполняется…`. Аргументы не показываются, хотя
   `ToolCallStartedEvent` их уже несёт (`AgentEvent.cs:22`). Таймера нет.
4. **Вывод shell-тулзы невидим во время исполнения**: `ShellService.RunAsync`
   собирает пайпы через `ProcessSupport.ReadCappedAsync` и отдаёт результат
   только после выхода процесса (`ShellService.cs:101-156`). PTY и detach
   видны лишь через /processes (tail лога).
5. **Attachment'ы — тупик**: автокаппинг (`AgentLoop.ApplyOutputCap`,
   `AgentLoop.cs:278-317`) кладёт крупный вывод в
   `data/agents/<id>/attachments/` и оставляет в контенте тег
   `<attachment path="...">` — в UI это обычный текст. Открыть файл из чата
   нельзя (панель «Файлы агента» показывает WorkDir, не attachments;
   `AgentFileService.ReadDataFile` песочницу `agents/<id>/` уже покрывает,
   но в чате не подключён).
6. **Длительность тулза не персистится нигде** — только live-наблюдение.

Основание в доках: steal-list §1.2 (читаемые аргументы QP — уже взяты,
остаток — статусы и типы), принцип «честность провалов» (§4.1 steal-list),
DESIGN.md §18 (руки агента: shell/PTY/detach).

## Волна 1 — карточки тулзов в чате (только UI, ядро не трогаем)

Файлы: `MessageView.razor`, `app.css`, `scroll.js`, новый
`Components/Chat/ReaderOverlay.razor`, хелперы в `ToolCallText.cs` (или
рядом — `ToolCallSummary`, `ToolResultStatus`).

- **Читаемое summary вызова**: `→ {name}({ключевой аргумент})`.
  `ToolCallSummary.Summarize(name, argumentsJson)` — эвристика по имени
  тулзы: shell→`command`, read_file/write_file/edit_file→`path`,
  grep→`pattern`, spawn_agent→имя/профиль воркера, дефолт→первый строковый
  аргумент, обрезка 60 символов. Парсит JSON один раз (System.Text.Json).
- **Читаемое summary результата**: по `ToolCallId` ищем вызов в
  `Conversation` (уже параметр `MessageView`) → `← {name} · {статус}`.
  Не нашли (старая история) — текущий вид с ID. Статус — из
  `ToolResultStatus.Classify(content)`: `Ok` / `Error` / `Cancelled` /
  `Timeout` (префиксы `Error:`, точное `(отменено)`, `exit N` при N≠0,
  `таймаут`). Первая строка результата — в title-тултип.
- **Стилизация по типу**: класс `tool-call tool-{name}` + CSS-переменные на
  тип (shell — моноширинный тёмный блок, файлы — компактный). Реестр
  рендеров НЕ заводим пока — класс + CSS покрывают «каждый тип отдельно»
  без абстракции; реестр — если типов станет много.
- **Провалы видны**: `.tool-error` / `.tool-cancelled` — рамка/цвет,
  автораскрытие (`open` у `<details>`). Успех — свёрнут.
- **Читать целиком**: превью 240px (как сейчас) → кнопка «развернуть»
  (класс `.expanded`, max-height снимается) → кнопка «в ридере» —
  оверлей-модалка. Оверлей извлекаем из workspace-ридера
  (`Workspace.razor:443-452`, `ReaderView`) в общий
  `ReaderOverlay.razor` (заголовок + путь + `<pre>` + ✕); workspace
  переводим на него же (одна реализация, два потребителя — конвенция
  ChatExport).
- **Копировать результат**: кнопка на каждой карточке результата
  (`copyToClipboard` уже есть в scroll.js).
- **Cross-link вызов↔результат**: `id="msg-{Id}"` на корневом div
  сообщения; из summary результата — ссылка-якорь на вызов (и обратно от
  вызова к результату, если найден): клик → скролл + подсветка
  (~1с, CSS-класс `.flash`, JS-хелпер в scroll.js).

Тесты: Host-юниты на `ToolCallSummary.Summarize` (по тулзе + дефолт +
обрезка) и `ToolResultStatus.Classify` (все статусы + обычный текст) —
конвенция `ToolCallTextTests`. Живой smoke: карточки, ридер, якоря.

## Волна 2 — attachment'ы: кликабельность + задел под картинки

> **ПЕРЕДАНО в MULTIMODAL.md волна 0 (решение владельца 2026-12-10):**
> мультимодальность реализует соседний чат по плану `MULTIMODAL.md`;
> его волна 0 («предпосылки») буквально поглощает этот раздел —
> `SaveAttachmentBytes`, raw-bytes эндпоинт `/api/agents/{id}/data?path=...`,
> рендер attachment'ов в MessageView (картинка → `<img>` с fallback-глифом,
> не-картинка → «📎 полный вывод»). Волна 2 здесь — ПРОПУСК (не делать
> дважды); раздел ниже сохранён как источник первоначального скоупа.
> Финальная сверка: что легло от MULTIMODAL волны 0 — отметить в обоих планах.

Файлы: `MessageView.razor` (рендер тега), новый минимальный эндпоинт
отдачи data-файлов, `IAgentStore`/`FileAgentStore` (bytes-вариант).

- **Парсинг тега**: в контенте tool-результата `<attachment path="...">`
  рендерим ссылкой «📎 полный вывод (N КБ)» (путь → display-имя, размер —
  из файла или из пометки «вывод обрезан» выше). Остальной текст — как есть.
- **Отдача**: минимальный эндпоинт `/api/agents/{agentId}/data?path=...`
  (те же правила API-key, что у остальных `/api/*`): валидация песочницы —
  копия логики `AgentFileService.ReadDataFile` (путь строго внутри
  `agents/<id>/`, traversal отсечён), content-type по расширению. Текстовые
  ридер открывает через этот эндпоинт или `ReadDataFile` — на выбор
  реализатора, важно одно: песочница и никаких абсолютных путей извне.
- **Картинки**: расширение `.png/.jpg/.jpeg/.gif/.webp` → `<img loading="lazy">`
  с `onerror` → fallback-глиф + подпись пути (QP-паттерн: никогда чёрный
  бокс, `MessageAttachment.cs`). Клик — открыть в новой вкладке.
- **Задел под бинарные attachment'ы**: `IAgentStore.SaveAttachmentBytes(
  AgentId, byte[] content)` + реализация в `FileAgentStore` (рядом с
  существующим `SaveAttachment`). Потребителей пока нет — это мост под
  мультимодальность (скриншоты юзера, картинки от тулз); текстовый путь не
  трогаем.

Тесты: Core — round-trip `SaveAttachmentBytes` + traversal-гарды
(по образцу тестов `SaveAttachment`); Host — парсинг тега/рендер ссылки
(статический хелпер), живой smoke: attachment-ссылка открывается, картинка
(подставленная синтетикой) рендерится.

## Волна 3 — живая консоль shell + длительность (ядро + UI)

### Ядро

- `ProcessSupport.ReadCappedAsync(reader, maxChars, Action<string>? onChunk = null)`
  — колбэк на каждый прочитанный чанк (до каппинга; исключения глотаем —
  стрим не роняет процесс).
- `IShellService.RunAsync(..., Action<string>? onOutput = null)` —
  опциональный параметр в конец сигнатуры (существующие вызовы не ломаются);
  `ShellService` прокидывает его в чтение stdout+stderr.
- `ToolContext.ReportOutput: Action<string>?` — супервайзер провязывает
  (рядом с `SaveAttachment`, `AgentSupervisor.cs:854-858`).
- `AgentLoopRequest.ToolOutputSink: Action<string, string>?` (callId, chunk):
  `AgentLoop` при исполнении каждого вызова кладёт в ToolContext
  `ReportOutput = chunk => sink(call.Id, chunk)`.
- Супервайзер: sink → `SafeEvents.Invoke(OnAgentEvent, id, new
  ToolOutputEvent(callId, chunk), OnEventError)` — тот же путь, что у
  событий генератора (`AgentSupervisor.cs:925`). Генератор AgentLoop не
  трогает (он заблокирован на `ExecuteAsync` — чанки идут мимо него, это
  осознанно: порядок «начал → чанки → закончил» сохраняется, вызовы
  последовательны).
- Новый event: `ToolOutputEvent(string CallId, string Chunk) : AgentEvent`
  (`AgentEvent.cs`).
- **Длительность**: `AgentLoop` меряет `Stopwatch` до/после каждого тулза;
  `ToolCallFinishedEvent` получает поле `DurationMs` (long?); tool-сообщение
  (`AddToolResponse`) — поле `ChatMessage.DurationMs` (long?), персист в
  history.jsonl (nullable-свойство, старая история → null).

### LiveHub

- `StreamState` += `CurrentToolName`, `CurrentToolArgs`, `ToolOutput`
  (StringBuilder), `ToolStartedAt`.
- `ToolOutputEvent` → дописать в `ToolOutput` + троттлинг `StreamChanged`
  (те же 100 мс, что у токенов); **в `_recent` НЕ кладём** (иначе чанки
  вытеснят осмысленные события из кольца — как TokenEvent,
  `LiveHub.cs:186-189`).
- `ToolCallStartedEvent` → имя+аргументы+время старта (аргументы уже в
  событии); `ToolCallFinishedEvent` → очистить `ToolOutput` (результат
  уедет в историю).
- `GetCurrentTool(agentId)` → `LiveTool?` (record: Name, ArgumentsJson,
  Output, StartedAt) вместо `string?` — сигнатурное изменение, потребители:
  `AgentChat.razor:165`, `Workspace.razor` (NodeModel.CurrentTool).

### UI

- Живой пузырёк (`AgentChat.razor:196-205`, `Workspace.razor:301-307`) →
  терминальный блок: строка `$ {команда/аргументы}`, растущий `<pre>` с
  выводом, таймер «N.Ns» (от StartedAt, перерисовка на StreamChanged),
  автоскролл вниз с залипанием (scroll.js — умное залипание уже есть).
- После завершения: полный вывод — в сообщении-результате (персистится как
  есть); в мета-строке результата — «· 3.2s» (DurationMs).
- `ChatExport.DescribeEvent`: явный кейс `ToolOutputEvent` → пропуск
  (в ленту не попадает, но switch должен быть честным).

Тесты: Core — `ProcessSupport` с onChunk (чанки приходят, исключение
колбэка не ломает чтение); e2e на скриптованном LLM: зонд-тулза дёргает
`ReportOutput` → в потоке событий `ToolOutputEvent` между Started и
Finished; `DurationMs` в tool-сообщении + round-trip через history.jsonl;
`ToolCallFinishedEvent.DurationMs`. Host — LiveHub: вывод копится, снимается
на Finished, в `_recent` не попадает, форма `GetCurrentTool`. Живой smoke:
долгая команда (`ping`/`Start-Sleep`) — растущая консоль, таймер, после
завершения результат в истории с длительностью.

## Волна 4 — панель «Процессы» в workspace

Файлы: `Workspace.razor` (нода: четвёртая панель после Памяти/Файлов/Событий,
`NodeUi.ProcessesOpen` по образцу `MemoryOpen`), при необходимости
`app.css`.

- Источник — `DetachedProcessManager.ListRecords(agentId)`: shell-detach
  И PTY трекаются там одинаково (`PtyTools.cs:109` — `_detached.Track`),
  поэтому одна панель покрывает оба вида.
- Строка записи: pid, команда, аптайм (живой) или «вышел: код N»
  (`DetachedProcessRecord.Alive/ExitCode/ExitedAt`), кнопка «лог».
- «Лог» — хвост через `AgentFileService.ReadDataFile` (FileShare.ReadWrite,
  большой файл → последние 64 КБ — уже реализовано); показ в том же
  `ReaderOverlay` (волна 1).
- Обновление: при открытии панели + на `LiveHub.Changed` (события выхода
  процесса уже приходят через супервайзер). Таймер-поллинг НЕ добавляем —
  Changed покрывает выходы, а рост лога виден при повторном открытии;
  если захочется живого тейла — отдельная мелкая доработка.
- `/processes` остаётся глобальным видом (без изменений).

Тесты: Core — `ListRecords` уже покрыт; Host — живой smoke: detach-процесс
виден в панели, лог открывается, выход отражается.

## Волна 5 — документация

- **DESIGN.md**: принцип «ни одного чёрного ящика» — всё, что агент
  запускает, observ-able: живое стримится (ToolOutputEvent), файловое
  тейлится (панель «Процессы», /processes). В §16.1 (событийный поток) —
  `ToolOutputEvent`.
- **Steal-list §6**: статус-волна (что закрыто этим планом).
- Этот план → «реализовано» с итогами проверок.

## Тесты (сводно)

- **Core**: ProcessSupport onChunk; ToolOutputEvent в e2e-потоке;
  DurationMs в tool-сообщении + round-trip history.jsonl;
  SaveAttachmentBytes (+ traversal-гарды); LiveHub — нет, он в Host.
- **Host**: ToolCallSummary/ToolResultStatus (юниты); LiveHub-состояния
  тулза (накопление/сброс/не-в-ленте/форма GetCurrentTool); живой smoke —
  карточки+ридер+якоря, attachment-ссылка, живая консоль, панель процессов.
- Конвенция репозитория: build 0 errors, `dotnet test` зелёный, живой smoke
  страниц (/agents/{id}/chat, /workspace) после каждой волны.

## Осознанно НЕ делаем (бэклог)

- **Сшивка вызова и результата в одну карточку** — решение владельца:
  параллельные вызовы + стилизация каждого типа отдельно. Компенсировано
  читаемыми summary и cross-link'ами.
- **Группировка длинных ходов** — решение владельца: чат — журнал работы
  автономного роя, схлопывать нельзя.
- **Пины процессов (вариант B)** — панель ноды уже группирует процессы по
  агенту, пингировать нечего. Вернуться, если появится сценарий «прицел
  директора» поверх графа.
- **Человеческий pty_send из UI** — это интерактивное управление чужим
  процессом (опаснее наблюдения), отдельная фича с обсуждением.
- **Мультимодальность** — план `MULTIMODAL.md` (соседний чат, в работе):
  content parts в ChatMessage/BuildMessage, скриншоты юзера в чат, «глаза»
  модели. **Вся волна 2 этого плана передана в его волну 0** (attachment'ы:
  bytes-хранение, эндпоинт отдачи, рендер) — здесь не дублируем.
- **Длительность в ленте событий** — не нужна (живой таймер + мета результата).

## Документация после реализации

- DESIGN.md §16.1: `ToolOutputEvent` в событийном потоке; принцип
  «ни одного чёрного ящика» (раздел рук агента / §18).
- Steal-list §6: статус.
- Этот план: статус + результаты проверок (тесты, smoke).

## Статус реализации

### Волна 1 (карточки тулз в чате) — ✅ 2026-12-10

- **Хелперы**: `ToolCallSummary.Summarize` (ключевой аргумент по имени
  тулзы: shell/pty_start→command, файлы→path, grep→pattern, spawn_agent→
  name/profile_id, …; дефолт — первый строковый/числьный аргумент;
  обрезка 60; переносы→пробелы; битый JSON → пусто), `ToolResult.Classify`
  (Ok/Error/Cancelled/Timeout по конвенциям кодовой базы: «Error: …»,
  «(отменено)», «exit code: N»/«exit N» при N≠0, «таймаут» внутри Error)
  + `Label`/`CssClass`/`FirstLine`.
- **MessageView.razor**: summary вызова `→ shell(git status)`; summary
  результата `← shell · ошибка` (имя тулзы по ToolCallId из Conversation,
  фолбэк — старый вид с ID); класс `tool-call tool-{name}` (стилизация
  по типу); провалы — цвет summary + подсветка карточки + автораскрытие
  (`open`); кнопки «развернуть» (класс `.expanded` + принудительный
  `details.open` через JS — нативный toggle summary не связать с
  Blazor-состоянием), «в ридере», «копировать»; cross-link «↑ вызов» /
  «↓ результат» (якоря `msg-{Id}` на всех сообщениях, скролл + flash
  ~1с); title-тултип — первая строка результата.
- **ReaderOverlay.razor**: общий оверлей-ридер, извлечён из workspace
  (`ReaderView`-рекорд теперь в компоненте); Workspace.razor переведён
  на него (одна реализация, два потребителя); CSS-классы `ws-reader-*` →
  `reader-*`.
- **scroll.js**: `flashMessage` (scrollIntoView + перезапускаемая
  CSS-анимация), `setDetailsOpen`.
- **app.css**: моноширинный шрифт в выводе тулз, статус-классы
  (tool-error/cancelled/timeout), `pre.expanded`, `.tool-actions`,
  `.tool-link`, `.flash`, shell-вывод темнее (консольный вид).

Проверка: build 0 errors; тесты 645 (Core 533 + Host 112): +44
(ToolCallSummaryTests 13 кейсов + ToolResultTests 31 кейс). Живой smoke
(история explorer'а с 14 реальными вызовами, подставленная директору
временно, после — восстановлена): `→ shell(dir /a V:\QwenShoggoth)`,
`← shell · ошибка`, 5 карточек провала с `open`, 20 cross-link'ов,
кнопки действий на месте; /workspace, /agents, /, /processes — 200.

### Волна 3 (живая консоль shell + длительность) — ✅ 2026-12-10

Примечание: волна выполнялась в общем рабочем дереве параллельно с
сессией MULTIMODAL (волна 0/1 того плана) — пересечения только в
AgentSupervisor.cs (разные регионы: Vision/AllowImages vs ToolOutputSink),
обе правки уцелели; тесты писались в отдельных файлах.

- **Ядро**: `ProcessSupport.ReadCappedAsync` получил `onChunk` (каждый
  прочитанный фрагмент до каппинга, исключения наблюдателя не ломают
  чтение); `IShellService.RunAsync` — опциональный `onOutput` в хвосте
  сигнатуры (ShellService прокидывает в stdout+stderr); `ToolContext.
  ReportOutput` (settable — AgentLoop привязывает на каждом вызове);
  `AgentLoopRequest.ToolOutputSink (callId, chunk)`; новый event
  `ToolOutputEvent(CallId, Chunk)` — эмитится напрямую в поток событий
  супервайзера (генератор заблокирован на ExecuteAsync, чанки идут мимо
  него; порядок «начал → чанки → закончил» сохраняется, вызовы
  последовательны).
- **Длительность**: Stopwatch вокруг ExecuteAsync в AgentLoop;
  `ToolCallFinishedEvent.DurationMs` + `ChatMessage.DurationMs` (long?,
  персист в history.jsonl; плейсхолдеры/маршрутизация — null; старая
  история → null).
- **LiveHub**: `StreamState` += CurrentToolName/CurrentToolArgs/
  ToolOutput/ToolStartedAt; `GetCurrentTool` возвращает `LiveTool?`
  (сигнатурное изменение, потребители обновлены); чанки копятся под
  общим троттлингом 100 мс (хелперы `GetOrCreateStream`/
  `TryThrottleStreamRaise` вынесены из AppendStream); ToolOutputEvent
  НЕ попадает в кольцо событий (фильтр наравне с TokenEvent).
- **UI**: живой пузырёк (AgentChat + Workspace) — терминальный блок:
  `→ {имя}` + таймер «N.Ns» (от StartedAt, перерисовка на StreamChanged)
  + аргументы (unescape) + растущий вывод; CSS `.tool-live-head/
  .tool-live-args/.tool-live-output` (моноширинный, тёмный).
  `ChatExport.DescribeEvent` — честный кейс ToolOutputEvent (пропуск).
- **Смоук живого хода не гонялся осознанно**: требует живого LLM-сервера
  и поимки стрима посреди хода; логика покрыта юнит-тестами (накопление
  в LiveHub, привязка callId в цикле, чанки ShellService), рендер —
  smoke страниц. Визуально проверить во время реального хода.

Проверка: build 0 errors; тесты 666 (Core 552 + Host 114): +9 своих
(ToolOutputStreamingTests 6 + ShellServiceStreamingTests 3) +2 в
LiveHubTests (накопление/сброс, не-в-кольце) +1 обновлён (ProbeTool
под LiveTool). Страницы /agents/{id}/chat, /workspace, /agents,
/processes — 200 (смоук на подставленной истории, восстановлена).

### Волна 4 (панель «Процессы» в workspace) — ✅ 2026-12-10

- **Workspace.razor**: четвёртая панель ноды «Процессы» (тумблер в меню
  ⋮ между «Файлы агента» и «Последние события», `NodeUi.ProcessesOpen`).
  Источник — `DetachedProcessManager.ListRecords(agentId)`: shell-detach
  и PTY трекаются одинаково, один список покрывает оба. Строка: pid,
  команда (truncate 50), статус (`жив` + аптайм / `вышел, код N`),
  кнопка «лог» → tail через `AgentFileService.ReadDataFile` в общем
  `ReaderOverlay` (волна 1). Обновление — на каждом `Hub.Changed`
  (выходы процессов приходят через wake-события; таймер-поллинг не
  добавлен, как и договаривались).
- **CSS**: `.ws-process-list/.ws-process-row/.ws-process-pid/.ws-process-cmd`.
- **БАГ, НАЙДЕННЫЙ СМОУКОМ ( Processes.razor, волна 4 «Процессы»)**:
  локальная переменная `var groups` в `Refresh()` затеняла одноимённое
  поле — все добавления уходили в локаль, поле навсегда оставалось
  пустым. Страница /processes всегда показывала «Процессов нет» даже
  при живых процессах. Смоук волны 4 тогда проверял только «200 +
  пустое состояние» (процессов не было), дефект не всплыл. Починено:
  локаль переименована в `found`, поле присваивается в конце.
  Урок: смоук «страница отдаёт 200» не проверяет содержимое — для
  страниц с данными нужен смоук с данными.
- **Тест**: `DetachedLoadReproTests` (Core) — рукописный processes.json
  → LoadAgent → ListRecords (production-цепочка персиста).

Проверка: build 0 errors; тесты 667 (Core 553 + Host 114). Живой смоук
в браузере: панель показывает 3 синтетические записи (живой pid с
аптаймом «жив 13м 5с», две мёртвые с кодами), кнопка «лог» открывает
ридер с содержимым файла; /processes после фикса рендерит таблицу со
всеми записями. Синтетика удалена после смоука.

### Волна 5 (документация) — ✅ 2026-12-10

- **DESIGN.md §16.1**: `ToolOutputEvent` в событийном потоке (живая
  консоль, порядок «начал → чанки → закончил», фильтр кольца событий)
  + `DurationMs`.
- **DESIGN.md §18.6** (новый): принцип «ни одного чёрного ящика», живая
  консоль, панель «Процессы», карточки тулз, осознанные «нет»
  (человеческий pty_send, группировка ходов).
- Steal-list §6 не тронут: TOOL_VISIBILITY — не QP-заимствование,
  его статус живёт в этом плане.
- Этот план → «реализовано».

Итоговые проверки: build 0 errors; тесты 667 (Core 553 + Host 114);
живой смоук волн 1 и 4 (страницы + браузер); смоук волн 3 — юнит-тесты
(живой ход с LLM-сервером не гонялся: логика стрима покрыта, UI-рендер
подтверждён смоуком страниц).