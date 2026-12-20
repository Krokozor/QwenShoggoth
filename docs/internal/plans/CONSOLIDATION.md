# Консолидация проекта перед расширениями

**Статус:** ЗАМОРОЗКА (2026-12-20). Программа консолидации закрыта
по плану `CLOSING.md`: ветка `consolidation` (26 коммитов), полный
прогон зелёный, smoke канвы и промпта пройдены. Фронты: контракты —
закрыты; `AgentSupervisor` — 4 коллаборатора, ход под
characterization-тестами; промпт — per-turn сборка (`SHELF_PROMPT.md`);
страницы и `Api` — скелеты; `SlotManager`, `RunClaimedTurnAsync`,
`Program.cs`, `workspace.js`/CSS — намеренно не тронуты, с причинами
в тексте документа. Дальше — только фичи и полировка.
**Цель:** проект разросся — добавление нового функционала и параллельная
работа на нём всё рискованнее. Консолидировать перед расширениями:
повысить чистоту и качество кода, не меняя поведение.

## Принципы (выработаны на «Пространстве»)

- Без big-bang-переписывания. Поведение не меняется; каждый шаг —
  сборка + полные тесты зелёные, логический коммит.
- Сначала страховка, потом резка: чистая логика под тесты,
  characterization-тесты на текущее поведение, guard-тесты на контракты.
- Резать по ответственности, а не ради размера. Файл большой сам по себе
  не диагноз — диагноз это связность и отсутствие швов.
- Один фронт за раз. Параллельно не трогать соседние god-файлы.
- Не менять форматы (`data-*`, ключи localStorage, wire-форматы) без
  миграции существующих значений пользователей.
- Размеры ниже — число строк файла (`.Count`); `Measure-Object -Line`
  недосчитывает и не использовать для таких таблиц.

## Инвентарь (измерено 2026-12-20)

| Файл | Строк | Содержание / риск |
|---|---|---|
| `src/Shoggoth.Core/Runtime/AgentSupervisor.cs` | 3816 | спавн/kill, wake-цикл, ход, персистентность, маршрутизация, серверные предпочтения, полки — главный godclass, в ядре |
| `src/Shoggoth.Host/wwwroot/workspace.js` | 3320 | один IIFE, одно `state` — канва; резка на модули отложена осознанно |
| `src/Shoggoth.Host/wwwroot/app-workspace.css` | 3081 | стили по волнам фич; каскад — резка отложена осознанно |
| `src/Shoggoth.Infrastructure/Browser/PlaywrightBrowserHub.cs` | 1833 | Playwright I/O, сессии страниц, загрузки — тяжело тестируется без браузера |
| `src/Shoggoth.Host/Components/Pages/AgentChat.razor` | 1718 | второй чатовый экран; композер намеренно не унифицирован (файловая модель драфтов) |
| `src/Shoggoth.Core/Slots/SlotManager.cs` | 1340 | здоровье/аренда слотов, конкурентный доступ |
| `src/Shoggoth.Host/Components/SettingsTabs/UiSettings.razor` | 1314 | настройки интерфейса, много JS-интеракций |
| `src/Shoggoth.Core/Tools/Browser/BrowserTools.cs` | 1255 | тулзы браузера поверх хаба |
| `src/Shoggoth.Host/Components/Pages/Agents.razor` | 1227 | карточки агентов; уже использует общий `ChatComposer` |
| `src/Shoggoth.Core/Tools/Management/ManagementTools.cs` | 1109 | менеджмент-тулзы директора |
| `src/Shoggoth.Host/Api.cs` | 1094 | HTTP API всех ресурсов одним файлом |
| `src/Shoggoth.Core/Tools/Web/WebFetchTool.cs` | 1094 | fetch, outline/format, регрессии |
| `src/Shoggoth.Host/Program.cs` | 1157 | композиционный корень, регистрации, LiveHub |
| `src/Shoggoth.Host/Components/AgentNode.razor` | 1050 | нода агента в канве (результат декомпозиции Workspace) |

Guard-тесты слоёв (`ArchitectureGuardTests`) — 5 проверок csproj
(TFM, ProjectReference, запрещённые пакеты). Это хорошо, но это только
структура сборки: контракты C#↔JS и поведение ядра ими не покрыты.

## Фронты (по приоритету)

### 0. Контракты и страховка (сейчас)

- ✅ Реестр ключей localStorage + `WorkspaceJsStorageKeysTests`
  (WORKSPACE_DECOMPOSE, чекпойнт).
- ✅ Guard-тест `data-*` контракта: `WorkspaceNode.razor` ↔ `workspace.js`
  (`dataset.*`) — `WorkspaceJsContractTests`.
- ✅ Guard-тест `window.workspace` API: каждое имя, вызываемое из
  Razor/C#, определено в блоке `window.workspace = { ... }`.
- Дальше по той же схеме, если контракт подтвердится grep'ом:
  `data-draft-key`/`data-autogrow`/`data-paste-agent` (scroll.js),
  `data-priorities-for` (syncPrioritiesPanels).

### 1. `AgentSupervisor` (отдельный фронт, ядре)

Сначала characterization-тесты на поведение, затем вынос **одной**
подсистемы за интерфейс. Кандидаты после исследования:
персистентность (запись/восстановление сессий), разрешение серверных
предпочтений/слотов, маршрутизация финального текста. Ход
(`RunClaimedTurnAsync`, ~400 строк) трогать последним — он самый
связанный с `AgentLoop` и состоянием сессии. Не «побочный рефакторинг».

- ✅ Первый срез (2026-12-20): `AgentSupervisorCharacterizationTests`
  (26 тестов) — `ValidateServerPreference` (раньше 0 прямых тестов),
  `AgentCountNoun`, `TruncateText`. Хелперы переведены `private` →
  `internal` только ради тестов.
- ✅ Вынос разрешения серверных предпочтений в
  `ServerPreferenceResolver` (`NormalizeProfile` / `Validate` /
  `Effective` / `IsSoft`, тела дословно; в супервайзере остались
  тонкие обёртки с прежними сигнатурами). Полный Core: 1753 зелёных.
- ✅ Полки тулзов — `ShelfManager` (Activate/Deactivate/FlushPending/
  FindUnused/OnCompacted, тела дословно; коллаборатор на делегатах,
  как `AgentHistorySurgery`). Тесты полок переведены на менеджер
  напрямую. Полный Core: 1753 зелёных.
- ✅ Маршрутизация финального текста — `FinalTextRouter` (Route /
  HasActiveDescendant / HasLiveSpawner / BuildSubordinateStatus /
  FormatReportedTask, тела дословно; форматирование `AgentCountNoun`/
  `TruncateText` переехало с ним). 12 изолированных тестов веток,
  включая недостижимые через публичный API (мёртвый спавнер, сам себе
  спавнер, подавление сигнала внимания при активном потомке).
  Полный Core: 1765 зелёных.
- ✅ Аренда слотов хода — `TurnLeaseAcquirer` (AcquireWithRetry /
  AcquireOrReuse / RecordServerFallback, тела дословно; предпочтения и
  raise SessionsChanged — делегатами, полки — через `ShelfManager`).
  5 тестов `RecordServerFallback` (анти-спам, flush при смене сервера).
  Полный Core: 1775 зелёных.
- ✅ Ход (`RunClaimedTurnAsync`): characterization-тесты исходов
  (`RunClaimedTurnCharacterizationTests`, 6 тестов) — предотменённый
  токен, пауза, Kill во время хода (состояние остаётся Dead), таймаут
  HttpClient vs отмена, `LastError`/уведомление спавнера при ошибке.
  Полный Core: 1781 зелёных.
- Вынос хода — **отклонён осознанно**: метод зависит от ~20
  коллабораторов и разделяет с finally мутабельные локальные состояния
  (`request`/`migrator`/`holdLease`/`trace`). Вынос дал бы god-метод в
  другом классе при том же риске; страховка-тесты — достаточная
  подготовка, если когда-нибудь понадобится. Фронт `AgentSupervisor`
  закрыт.

### Промпт: модульность (`SHELF_PROMPT.md`)

Слои промпта собраны на ход по образцу `SystemPromptAssembler` из
QwenPlayground: база (оверрайд ?? профиль) → индекс полок (`ShelfIndex`)
→ слои памяти L1–L3 из `layers.json`. Промпт производный, историю не
мутирует. `<state>`/анонсы не портированы — анонс смены полки даёт сам
индекс на следующем ходе. Осталось: батчинг staged-деактиваций по смене
base-промпта, слои сверх полок (сессия/внешние инструменты) — по мере
реальной потребности.

### 2. Страницы хоста после Workspace

По образцу Workspace: `@code` → partial-классы, разметка →
компоненты, чистая логика → тесты. Порядок: `AgentChat` (но композер
не трогать — файловая модель драфтов), `Agents`, `UiSettings`.

### 3. Ядро и инфраструктура

- ✅ `SlotManager` — characterization-тесты конкурентных сценариев
  (`SlotManagerCharacterizationTests`, 4 теста): одиночная half-open
  проба, жёсткий/мягкий исчерпанный список, идемпотентность `Release`
  под конкуренцией. Полный Core: 1785 зелёных. Вынос из менеджера —
  **отклонён осознанно**: здоровье, CRUD endpoint'ов и выбор маршрута
  делят одни словари (`_endpoints`/`_gates`/`_health`) под одним
  `_gate`; разделение словарей по классам плодило бы координацию
  вместо инкапсуляции. `PriorityGate` и `SlotLeaseLlmClient` уже
  вынесены; остальное связно.
- `PlaywrightBrowserHub` — вынос чистой политики (имена файлов,
  ёмкость, idle) под тесты, I/O оставить в хабе.
- Тулзы (`BrowserTools`, `ManagementTools`, `WebFetchTool`) — только
  если найдётся дубль или связная подсистема; размер сам по себе
  не повод.

### 4. Композиционный корень

- ✅ `Api.cs` — разрез по ресурсным областям: partial-классы
  Projects/Board/Background/Browser/Agents (32 маршрута — идентичны,
  проверено сравнением). WS-пампинг и DTO остались в `Api.cs`.
- `Program.cs` — **не разрезан осознанно**: top-level statements с
  линейным потоком (builder → сервисы → `app.Run()`), только две
  локальные функции. Перевод в явный класс потребовал бы продеть
  десятки локалов через методы — риск выше пользы; регистрация
  сервиса и так локальный правок.

### Отложено осознанно

- Разбивка `workspace.js` на ES-модули и `app-workspace.css` по
  фичам ради размера — риск сломать канву/каскад выше выгоды.
  Ценность выше у Playwright smoke-теста канвы.
- Общий `ChatComposer` для `AgentChat` — файловая модель драфтов
  там намеренная; миграция рискует несохранёнными черновиками.
- Новые partial-классы ради размера, если ответственность уже разнесена.

## Чекпойнт программы

Программа считается завершённой, когда: каждый фронт выше закрыт
сборкой + полными тестами, guard-тесты покрывают все неявные контракты
C#↔JS, а в этом документе отмечено, что сделано, а что отклонено.
