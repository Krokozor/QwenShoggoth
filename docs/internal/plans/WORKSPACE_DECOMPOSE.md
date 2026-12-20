# Распутывание «Пространства» (Workspace)

**Статус:** чекпойнт выполнен (2026-12-20): фазы 0–3 + панели нод — ✅,
закоммичено (`785f40f` фаза 0, `5f2532d` композер/панели, `d51c6c2`
скелет), guard-тест дрейфа ключей `workspace.js` добавлен, доки
синхронизированы. Фаза 4 и `AgentSupervisor` — отдельными фронтами ниже.
**Цель:** страница «Пространство» — один из самых больших и запутанных
кусков хоста. Распутать без big-bang-переписывания: поведение не меняется,
рефакторинг идёт маленькими, проверяемыми шагами.

## Диагноз (измерено на момент старта)

| Файл | Строк | Содержание |
|---|---|---|
| `src/Shoggoth.Host/Components/Pages/Workspace.razor` | 2713 | разметка ~900 + `@code` ~2000, ~100 методов, 12 `@inject` |
| `src/Shoggoth.Host/wwwroot/workspace.js` | 3156 | один IIFE, ~108 функций, один глобальный `state` |
| `src/Shoggoth.Host/wwwroot/app-workspace.css` | 2674 | стили по «волнам» фич |

Страница делает всё сразу: построение `NodeModel` (`Rebuild`), дерево-раскладку
`Layout()`, состояние нод (`NodeUi`), чат/композер, управление агентами
(kill, спавн из палитры, настройки ноды, приоритеты серверов), рельс/виджеты,
оверлеи и жизненный цикл подписок. Агент-нода живёт инлайн внутри одного
`@foreach` (остальные ноды — `BrowserNode`/`TodoNode`/`ProcessNode`/`BoardNode`
— уже вынесены по образцу, `WorkspaceNode` — только оболочка с `Header`/`Body`).
Композер дублируется в `AgentChat.razor` и `Agents.razor`. Страница и JS
склеены неявными контрактами (ниже). В `tests/Shoggoth.Host.Tests` нет
bunit-тестов компонентов — резать только через вынос чистой логики под xunit.

## Контракт C# ↔ JS (Фаза 0 — инвентарь)

### `data-*` атрибуты нод (рендер — `WorkspaceNode.razor`, читает `workspace.js`)

| Атрибут | Значение | Кто читает |
|---|---|---|
| `data-agent-id` | id ноды (агент / `__files` / `__board` / `proc-*` / `todo-*` / браузер) | всё в `workspace.js` — ключ раскладки, рёбер, снапшотов |
| `data-parent` | id родителя или пусто | рёбра иерархии, умный спавн |
| `data-flow-in` | `"fromId:epochMs,..."` — потоки «кто писал в эту ноду» | пульсы/кометы; свежесть считает JS по своим часам |
| `data-state` | `Idle`/`Running`/`Waiting`/`Dead` или пусто | биолюминесценция (светится только `Running`) |
| `data-auto-x` / `data-auto-y` | дефолтная позиция из `WorkspaceLayout` | стартовая позиция до оверрайда из localStorage |

Прочие атрибуты: `data-autogrow` + `data-draft-key` + `data-paste-agent`
на textarea композера (`scroll.js` — автоподгон высоты, paste-вложения);
`data-priorities-for` на панели приоритетов (`workspace.syncPrioritiesPanels`).

### `window.workspace` API (объявлен в конце `workspace.js`)

`init(canvasId)`, `fit()`, `resetLayout()`, `restoreLayout()`,
`pinBodies(force)`, `syncPrioritiesPanels()`, `nodeAtPoint(x, y)`,
пресеты: `set/getEdgeStyle`, `set/getSpawnStyle`, `set/getAnimEnabled`,
`set/getSquirmEco`, `set/getNodeSep`, `setBg(patch)` / `getBg()`,
и `*Saved()`-варианты, читающие localStorage напрямую (для Настроек,
где `workspace.init` ещё не вызывался). Вызываются из `Workspace.razor`
и `SettingsTabs/UiSettings.razor`.

### localStorage

Реестр — `src/Shoggoth.Host/WorkspaceStorageKeys.cs` (C#-сторона, значения
зафиксированы тестами `WorkspaceStorageKeysTests`). JS-сторона — константы
в начале `workspace.js`; менять ключ в одном месте без другого — баг.

| Ключ | Владелец | Назначение |
|---|---|---|
| `shoggoth.chat.lock.<agentId>` | общий | замок скролла чата (канва ↔ `AgentChat`) |
| `shoggoth.chat.draft.<agentId>` | общий | черновик композера |
| `shoggoth.ui-prefs-v1` | `UiPrefs` | личные настройки отображения |
| `shoggoth.rail.kanban-mode-v1` | C# | режим виджета «Канбан» в рельсе |
| `shoggoth.workspace-layout-v1` / `-prev-v1` | JS | раскладка нод / снапшот для «Отменить» |
| `shoggoth.workspace-{edge-style,spawn,anim,squirm-eco,bg,sep}-v1` | JS | пресеты и режимы канвы |

## Фазы

### ✅ Фаза 0 — контракт и чистая логика (2026-12-20)

- Этот документ + реестр `WorkspaceStorageKeys` (все три страницы
  переведены на него, строки не менялись).
- `WorkspaceLayout` — чистая раскладка дерева (вынос `Layout()`), 9 тестов.
- `WorkspaceFlow` — форматирование `data-flow-in` (вынос 5 одинаковых
  циклов из `Rebuild()`), 3 теста. Реестр ключей — 15 тестов.

### ✅ Фаза 1 — `AgentNode.razor` (2026-12-20)

- `@code` страницы перенесён в `Workspace.razor.cs` (механически,
  поведение не меняется; единственный Razor-синтаксис — `BuildRailWidgets`
  — остался маленьким `@code` в `.razor`).
- Типы ноды вынесены в `WorkspaceNodeModel.cs`: `WorkspaceNodeKind`,
  `WorkspaceNodeModel`, `WorkspaceNodeUi` (+ `Collapsed`).
- Общее изменяемое состояние нод — `AgentNodeStore` (драфты, вложения,
  замки, in-flight, autoGrow): страница владеет одним экземпляром.
- Тело агентской ноды (~630 строк разметки + ~50 методов) — компонент
  `Components/AgentNode.razor`: получает `Node`/`UiState`/`NodeStore`
  параметрами, сайд-эффекты страницы (kill, браузер, настройки ноды,
  лог процесса, TODO-нода, приоритеты) — через `EventCallback`.
  Страница — композиция нод + рельсом + оверлеями (~240 строк разметки).

### ✅ Фаза 2 — общий `ChatComposer` (2026-12-20)

- `Components/Chat/ChatComposer.razor`: чипы вложений, textarea, 📎,
  выбор файлов, Enter-отправка с гардами, драфт в localStorage
  (троттл 2 с). Состояние (драфт, вложения, uploads) — в компоненте;
  хост отвечает за отправку через `OnSend` и зовёт `ClearAfterSend()`.
  Селекты усилия/адресата и кнопки хода — слоты `BeforeTextarea` /
  `AfterTextarea`, порядок 📎/textarea — `AttachFirst`.
- Подключён в `AgentNode` (Workspace) и `Agents`. Page-level
  JSInvokable-колбэки (paste / upload-state) делегируют в реестр
  композеров по agentId. `AgentNodeStore` сужен до замков скролла.
- `AgentChat` сознательно не тронут: у него файловая модель драфтов
  (COMPOSER_STATE, `AgentDraftStore` + owner-гарды + per-element
  `chatPaste.attach`) — другая модель персистентности, миграция —
  отдельная задача с риском для несохранённых черновиков.
- Действия над сообщениями (правка/ролбэк/реролл) уже вынесены в
  общий `MessageView` — дублирования там нет.

### ✅ Фаза 3 — страница-скелет (2026-12-20)

- Панель «приоритеты» — компонент `Components/PrioritiesPanel.razor`
  (разметка + quick-setters приоритета/серверов/мягкости, `FmtCoord`).
- `Workspace.razor.cs` (~1400 строк по partial-классам) разбит на partial-классы по
  ответственности, поля и жизненный цикл остались в основном файле:
  `Workspace.Graph.cs` (Rebuild/Layout/Ui/TODO-ноды), `Workspace.Overlays.cs`
  (браузер/консоль/ридер/пины/настройки ноды/kill), `Workspace.Spawn.cs`
  (палитра, drop, настройки ноды, fit/tidy), `Workspace.Rail.cs`
  (саммари виджетов рельса). `BuildRailWidgets` остался в `.razor` —
  единственный `@<...>`-фрагмент.
- `Workspace.razor` — 286 строк (разметка + `BuildRailWidgets`): только канва и координация.

### ✅ Панели нод в общие компоненты (2026-12-20)

- `AgentProcessesPanel` — новый общий компонент (процессы дословно
  дублировались в `AgentNode` и `Agents`; кнопка «лог» — только при
  `OnOpenLog`, на /agents её не было и нет).
- `AgentMemoryPanel` / `AgentFilesPanel` / `AgentEventsPanel` получили
  вариант `Compact` с обёрткой `.ws-panel` — вид нод /workspace сохранён,
  на /agents и в чате рендер не изменился.
- `AgentNode` использует все четыре панели через компоненты
  (1050 строк); дубли `FormatUptime` убраны из обоих мест.

### Фаза 4 — JS и CSS (в конце)

JS: разбить монолит на ES-модули вокруг одного `state` (панорама /
рёбра+физика / спавн и анимации / фон / glue), если это понадобится —
канва-движок может жить одним файлом дольше. CSS: по фичам отдельными
`<link>`, как уже сделано с `app.css` vs `app-workspace.css`.

## Чекпойнт перед расширением (аудит, 2026-12-20)

Итоговая оценка после фаз 0–3 + панелей: слои Core ← Infrastructure ←
Host держат guard-тесты (`ArchitectureGuardTests`) — главный актив для
расширяемости, он не пострадал. UI заметно чище, но дальше резать
файлы ради размера — пустая работа: связность не снизилась, а потолок
безопасности UI — сборка + ручной дымовой прогон (bunit-тестов нет).

### Шаги чекпойнта (по приоритету)

1. ✅ **Закоммитить** все изменения итерации логическими коммитами по
   фазам (0 / композер+панели / скелет) — `785f40f`, `5f2532d`,
   `d51c6c2`. Промежуточные состояния собирались. Пуш — по запросу
   владельца.
2. ✅ **Guard-тест на дрейф ключей localStorage** — `WorkspaceJsStorageKeysTests`:
   множество литералов `shoggoth.workspace-*-v1` в `workspace.js` ровно
   равно реестру `WorkspaceStorageKeys`, плюс `ui-prefs` и префикс
   `chat.lock`. Ловит реальный класс багов (ключ поменян в одном месте —
   другая сторона молча теряет состояние).
3. ✅ **Сверить документацию** — счётчик тестов в README (было 1236,
   реально 2061), статус в `DESIGN.md` §14, ссылка на этот план.
4. **Отдельным заходом — `AgentSupervisor`** (3816 строк, 74 метода:
   спавн/kill, wake-цикл, inbox, маршрутизация, компакция, полки,
   приоритеты серверов — единственный настоящий godclass, и он в
   ядре). Сначала characterization-тесты на текущее поведение, потом
   вынос одной подсистемы за интерфейс. Не «побочный рефакторинг» —
   отдельный фронт работ.

### Отклонено осознанно

- Резать `workspace.js` (3320 строк, один IIFE) на ES-модули и
  `app-workspace.css` (3081 строка) по фичам ради размера: риск
  сломать канву/каскад выше выгоды; состояние JS одно, загрузка —
  plain-скриптами. Ценность выше у Playwright smoke-теста канвы
  (образец — `tests/project-switch.cjs`).
- Общий `ChatComposer` для `AgentChat` — файловая модель драфтов
  (COMPOSER_STATE) там намеренная; миграция рискует черновиками.
- Новые partial-классы `Workspace.*.cs` — разбиение по
  ответственности уже достигнуто, дальше это перестановка строк.

## Чего не делать

- Big-bang-переписывание, перенос на TS/React.
- Менять формат `data-*` / ключей localStorage без миграции существующих
  значений пользователей.
- Трогать параллельно `AgentSupervisor.cs` (3816 строк — единственный
  настоящий godclass, отдельный фронт работ, см. чекпойнт выше).
- Резать без страховки: каждая фаза — сборка + полные тесты зелёные,
  поведение не меняется.
