# Отчёт по архитектуре и тестовой культуре QwenPlayground

Исследованный репозиторий: `V:\QwenPlayground` (без git-репозитория в корне, по снимку окружения).

## 1. Архитектурные/guard-тесты

### Найденные файлы

- `tests/QwenPlayground.Core.Tests/ArchitectureGuardTests.cs`
- `tests/QwenPlayground.Core.Tests/LoopGuardTests.cs`
- `tests/QwenPlayground.Core.Tests/SubagentGuardsTests.cs`

Других `*Architecture*Tests.cs` / `*Guard*Tests.cs` в `tests/` не найдено.

### `ArchitectureGuardTests` — структурная граница Core/App

Файл: `tests/QwenPlayground.Core.Tests/ArchitectureGuardTests.cs:1-78`.

Смысл, заявленный в комментарии теста: граница `Core/App` должна держаться структурно (TFM/ссылки), а не только договорённостями; тест страхует от «помощного» регресса, который сделает Core Windows/UI-зависимым (`tests/QwenPlayground.Core.Tests/ArchitectureGuardTests.cs:6-13`, `48-55`).

| Guard | Как проверяется | Что охраняет |
|---|---|---|
| `Core_Tfm_IsNotWindows` (`:22-29`) | Читает `src/QwenPlayground.Core/QwenPlayground.Core.csproj` и regex-ом вытаскивает `<TargetFramework>`. | Core должен таргетить не-Windows TFM (нет суффикса `windows`), чтобы WPF/WinForms были физически недоступны. |
| `Core_HasNoDesktopUiFramework` (`:31-38`) | Текстовый поиск по `QwenPlayground.Core.csproj`. | В Core нельзя добавить `Microsoft.WindowsDesktop.App` / `UseWPF` / `UseWindowsForms`. |
| `Core_DoesNotReferenceApp` (`:40-45`) | Текстовый поиск по `QwenPlayground.Core.csproj`. | Core не должен ссылаться на `QwenPlayground.App.csproj` (защита от цикла/обратной зависимости). |
| `ViewModels_DoNotConstructCoreStores` (`:47-77`) | Сканирует все `*.cs` в `src/QwenPlayground.App/ViewModels` и ищет запрещённые строки-конструкторы. | VM не должны создавать собственные экземпляры Core-сторов (`MemoryStore`, `MemoryLayerStore`, `SessionStore`, `KvCacheController`); владение должно быть у композиционного корня, иначе появляются double-writer/невидимое дублирующее состояние. |

Механика проверки: **файловый/текстовый анализ** (чтение csproj + скан исходников ViewModel на запрещённые паттерны), без рефлексии и без загрузки сборок.

### `LoopGuardTests` — инварианты дедупликации tool-call в пределах одного сообщения

Файл: `tests/QwenPlayground.Core.Tests/LoopGuardTests.cs:1-99`.

Проверяет чистую логику `LoopGuard` (`QwenPlayground.Core.Agent.LoopGuard`): хеш вызова инструмента и удаление дубликатов. Контекст из комментария: дедупликация действует в пределах **одного** сообщения; на каждое сообщение `AgentLoop` создаёт свежий `seen`-набор (`:7-12`, `73-78`).

| Guard/инвариант | Как проверяется | Что охраняет |
|---|---|---|
| `Hash_SameCall_SameHash` (`:15-21`) | Прямой вызов `LoopGuard.Hash` для одинаковых name+args. | Идентичный вызов даёт стабильный одинаковый хеш. |
| `Hash_DifferentArgs_DifferentHash` (`:23-29`) | Сравнение хешей при разном аргументе. | Разные аргументы не схлопываются в один дубликат. |
| `Hash_DifferentName_DifferentHash` (`:31-36`) | Сравнение хешей при разном имени инструмента. | Одноимённые по args, но разные инструменты не считаются дубликатом. |
| `Hash_KeyOrderDoesNotMatter` (`:38-44`) | Два `JsonObject` с разным порядком ключей. | Канонизация аргументов независима от порядка ключей JSON. |
| `Hash_EmptyAndNullArgs_Equal` (`:46-51`) | Сравнение `new JsonObject()` и `null`. | Пустые/отсутствующие аргументы нормализуются одинаково. |
| `RemoveDuplicates_IntraMessage_KeepsFirstOccurrence` (`:56-68`) | `RemoveDuplicates` на списке с повтором внутри одного набора. | Внутри одного сообщения остаётся первое вхождение, повтор вырезается. |
| `RemoveDuplicates_DifferentMessages_NewSetPerMessage_SecondMessageKept` (`:70-83`) | Два вызова `RemoveDuplicates` с **разными** `HashSet`. | Идентичный вызов в другом сообщении не считается дубликатом (легитимный повтор после границы сообщения). |
| `RemoveDuplicates_NoDuplicates_ReturnsSameReference` (`:85-91`) | Сравнение `Assert.Same` на исходном списке. | При отсутствии дублей нет лишних аллокаций/копирования. |
| `RemoveDuplicates_AllDuplicates_ReturnsNull` (`:93-98`) | Передаётся уже «виденный» хеш. | Полностью дублированный пакет отбрасывается целиком (`null`). |

Механика: **чистые unit-тесты** над функциями хеширования/фильтрации (без рефлексии, без IO).

### `SubagentGuardsTests` — ограничения субагента (безопасность/скоуп)

Файл: `tests/QwenPlayground.Core.Tests/SubagentGuardsTests.cs:1-103`.

Проверяет две линии защиты, описанные в комментарии: hard-blacklist в `ToolRegistry` по скоупу и глубина спавна (`SpawnDepth`, `AsyncLocal`) в самом инструменте (`:10-16`).

| Guard/инвариант | Как проверяется | Что охраняет |
|---|---|---|
| `ToolRegistry_SubagentScope_SpawnIsHardDenied_EvenIfProfileAllows` (`:24-34`) | `ToolRegistry.ExecuteAsync` с контекстом `SlotAllocation.Subagent` и `allowedTools`, содержащим `spawn_subagent`. | Субагент не может спавнить субагентов даже при «разрешающем» профиле; hard-deny срабатывает до профиля. |
| `ToolRegistry_SubagentScope_RebuildSelfIsHardDenied` (`:36-45`) | `ExecuteAsync` для `rebuild_self` в subagent-скоупе. | Субагент не может пересобирать приложение. |
| `ToolRegistry_MainScope_SpawnPassesBlacklist` (`:47-60`) | `ExecuteAsync` для `spawn_subagent` в `Main`-скоупе; проверяется отсутствие `hard-denied`/`not available in this scope`. | Blacklist не блокирует main-скоуп (дальнейшее поведение инструмента специально вне скопа теста). |
| `ToolRegistry_SubagentScope_OtherToolsNotDenied` (`:62-72`) | `ExecuteAsync` для `read_file` в subagent-скоупе. | Hard-deny точечный: обычные инструменты не блокируются этим механизмом. |
| `SpawnDepth_RunAsSubagentAsync_SetsAndRestores` (`:74-82`) | Проверка `SpawnDepth.Current` до/внутри/после `RunAsSubagentAsync`. | Глубина спавна корректно устанавливается и восстанавливается. |
| `SpawnDepth_Nested_IncreasesAndRestores` (`:84-91`) | Вложенный `RunAsSubagentAsync`. | Вложенность увеличивает глубину и корректно откатывается. |
| `SpawnSubagentTool_DepthGuard_RefusesInsideSubagentTurn` (`:93-102`) | Реальный `SpawnSubagentTool.ExecuteAsync` внутри `SpawnDepth.RunAsSubagentAsync` (глубина 1). | Инструмент сам отказывает при превышении глубины до обращения к `Main`. |

Механика: unit-тесты на реальном `ToolRegistry`/`SpawnSubagentTool`/`SpawnDepth` с контролируемым `ToolContext`; без файловой системы и без реальной LLM.

## 2. Тестовые швы в `src/QwenPlayground.Core`

Ниже — швы (dependency seams), видимые по конструкторам/полям/записям запросов. Фокус на внедряемых делегатах/фабриках/часах/корнях каталогов (включая примеры из задания).

| Класс | Шов (поле/параметр) | Что заменяет / зачем | Пример теста, который использует |
|---|---|---|---|
| `Agent.TurnPipeline` (`src/QwenPlayground.Core/Agent/TurnPipeline.cs:37-38,50,52,66-73,92,105`) | `_runLoop: Func<AgentLoopRequest, IAsyncEnumerable<AgentEvent>>` (+ `onStatus`/`onGeneratingChanged`/`queuedMessage` как делегаты) | Подменяет реальный `AgentLoop.RunAsync` (LLM/инструменты) детерминированным генератором событий; позволяет тестировать FSM/оркестрацию хода без сети и модели. | `tests/QwenPlayground.Core.Tests/TurnPipelineTests.cs:16,95-110,171,194,219,...` — тесты собирают `TurnPipeline` с зависимостями в памяти и гоняют `RunTurnAsync`. (В этом файле шов `runLoop` используется через конструктор пайплайна; отдельные scripted-source тесты также есть в `AgentLoopTests`.) |
| `Agent.AgentLoop` / `AgentLoopRequest` (`src/QwenPlayground.Core/Agent/AgentLoop.cs:30-33`; `src/QwenPlayground.Core/Agent/AgentLoopRequest.cs:54,57,60,63,72,85,91,107,113,131`) | Делегаты/фабрики в запросе: `CompletionSourceFactory`, `ToolExecutor`, `ToolDefinitionsProvider`, `StateProvider`, `SystemPromptProvider`, `ContextBudgetGuard`, `SessionRoot`/`SetSessionRoot`, `OnFactSaved`, `QueuedMessageProvider` | Заменяет реальный LLM-completion source, выполнение инструментов, провайдеры промпта/состояния и доступ к окружению; делает цикл агента воспроизводимым. | `tests/QwenPlayground.Core.Tests/AgentLoopTests.cs:16-18,33,151-185` — создаёт `AgentLoop`, подставляет `ScriptedCompletionSource` через `CompletionSourceFactory` и перехватывает вызовы через `ToolExecutor`. |
| `Compaction.ContextMaintenance` (`src/QwenPlayground.Core/Compaction/ContextMaintenance.cs:34,39,41,43-45,47,56-70,84-89`) | `completeStructured` (`Func<...,Task<string?>>`), `countNextTokens`, `effectiveSize`, `currentSessionId`, `storeFactory` (`Func<MemoryStore>`), `layerStoreFactory` (`Func<string, MemoryLayerStore>`), `Ui` (набор action-доступа к UI), `onCompacted` | Отделяет FSM-компактизацию от реального LLM, реального подсчёта токенов, реальных сторожей и файловой раскладки; позволяет подменить фабрики хранилищ на temp/тестовые. | `tests/QwenPlayground.Core.Tests/ContextMaintenanceTests.cs:24-45` — передаёт тестовые делегаты `complete/countTokens/sessionId` и `layerStoreFactory: id => new MemoryLayerStore(_root)`. Также используется из `TurnPipelineTests.cs:71-94` с заглушками. |
| `Heartbeat.HeartbeatController` (`src/QwenPlayground.Core/Heartbeat/HeartbeatController.cs:25-31,38-48,57-61`) | `isBusy`, `heartbeatEnabled`, `intervalMinutes`, `setStatus`, `startTurn`, `flushMemory`, `clock` (`Func<DateTime>`, default `DateTime.UtcNow`), опц. `background`/`watchdogGuard` | Заменяет реальное время, состояние занятости, запуск хода, flush памяти и фоновые эффекты; даёт детерминированный тайминг. | `tests/QwenPlayground.Core.Tests/HeartbeatControllerTests.cs:30-57,174,231,251,269-276` — управляет временем через `_now`/`clock: () => _now`, подменяет `startTurn`/`flushMemory`/`isBusy`, проверяет busy/wake/error-поведение. |
| `Sessions.ChatSessions` (`src/QwenPlayground.Core/Sessions/ChatSessions.cs:26,28-41,44`) | Корень каталога `root` (ctor) + внутренний `_store = new SessionStore(_root)`; также есть `DirectoryFor(id)` | Изолирует файловое хранение сессий от реального `sessions/` в workspace; позволяет работать в temp-каталоге. | `tests/QwenPlayground.Core.Tests/ChatSessionsTests.cs:18,29,41,52,60,...,182-187` — создаёт `new ChatSessions(_root)` в temp и чистит каталог в `Dispose`. |
| `Sessions.SessionStore` (`src/QwenPlayground.Core/Sessions/SessionStore.cs:96-100`) | Корень каталога `directory` (ctor) | Подменяет реальный каталог сессий/индекса. | Косвенно через `ChatSessionsTests` (ChatSessions внутри создаёт `SessionStore` на переданном root); прямых выделенных тестов `SessionStore` в списке не искал отдельно. |
| `Memory.MemoryStore` (`src/QwenPlayground.Core/Memory/MemoryStore.cs:24-34`) | Корень каталога `directory` (ctor, default `memories/`) | Изолирует память от реального каталога. | Используется как фабрика по умолчанию/подмена в `ContextMaintenance` (`storeFactory`, default `new MemoryStore()` — `src/QwenPlayground.Core/Compaction/ContextMaintenance.cs:47,68,84`). Прямой тестовый пример с подменой каталога — типовой seam; в просмотренных maintenance-тестах подменялся `layerStoreFactory`. |
| `Memory.MemoryLayerStore` (`src/QwenPlayground.Core/Memory/MemoryLayerStore.cs:17-28`) | Корень каталога `directory` (ctor, default `sessions/main`) | Изолирует `layers.json` per-session. | `tests/QwenPlayground.Core.Tests/ContextMaintenanceTests.cs:34,44` (через `new MemoryLayerStore(_root)` и `layerStoreFactory`); `tests/QwenPlayground.Core.Tests/MemoryLayerStoreTests.cs:6-16` (temp dir). |
| `Sessions.ContextBackupStore` (`src/QwenPlayground.Core/Sessions/ContextBackupStore.cs:16-26`) | `sessionsRoot` и опц. `backupsRoot` (ctor) | Перенаправляет backup/restore из реальных `sessions/` и `backups/` в temp. | `tests/QwenPlayground.Core.Tests/ContextBackupStoreTests.cs:8-26` (`_root/_sessionsRoot/_backupsRoot` в temp). |
| `Runtime.BackgroundWork` (`src/QwenPlayground.Core/Runtime/BackgroundWork.cs:18-24,31-44`) | `report: Action<string>` (+ опц. `TurnRegistry`) | Перехватывает отчёты об ошибках фоновых задач вместо UI/лог-сайда. | `tests/QwenPlayground.Core.Tests/HeartbeatControllerTests.cs:41,56` (собирает ошибки в список); `tests/QwenPlayground.Core.Tests/AppLifecycleTests.cs:25,38,53` аналогичный паттерн с action-репортом. |
| `Runtime.AppLifecycle` (`src/QwenPlayground.Core/Runtime/AppLifecycle.cs:37`) | `reportError: Action<string>` | Перехватывает ошибки shutdown-хуков. | `tests/QwenPlayground.Core.Tests/AppLifecycleTests.cs:25,38,49-53`. |
| `Inference.KvCacheController` (`src/QwenPlayground.Core/Inference/KvCacheController.cs:30-35`) | `endpoint: Func<string>?`, `HttpMessageHandler?` | Подменяет адрес LLM-сервера и HTTP-транспорт. | Прямой тестовый файл: `tests/QwenPlayground.Core.Tests/KvCacheControllerTests.cs` (по имени присутствует в наборе тестов; шов виден по сигнатуре). |
| `Probes.LlmProbeClient` / `ProbeBreaker` (`src/QwenPlayground.Core/Probes/LlmProbeClient.cs:60`) | `utcNow: Func<DateTime>?` (breaker) и др. transport/slot seams в probe-клиенте | Контроль времени для cooldown/поведения breaker, изоляция от реального времени. | `tests/QwenPlayground.Core.Tests/LlmProbeClientTests.cs` / `LlmProbeClientSelfTests.cs` (файлы присутствуют; `utcNow` seam виден в коде). |
| `Subagents.SpawnDepth` (`src/QwenPlayground.Core/Subagents/SpawnDepth.cs:21`) | Скоуп через `RunAsSubagentAsync(Func<Task<T>>)` (AsyncLocal-глубина) | Детерминированно эмулирует «мы внутри хода субагента» без реального спавна. | `tests/QwenPlayground.Core.Tests/SubagentGuardsTests.cs:74-102`. |

Примечание по охвату: в Core много других делегатных швов по тому же паттерну (`AgentRuntime.SettingsProvider/Confirm`, `MailMonitor` фабрики/settings/wake, `DetachManager.Register`, `QcpClient.QueryHandler`, `FileDependentCache` paths/build и т.д. — видно по `rg` по `Func<>/Action<>` в `src/QwenPlayground.Core`). В таблицу выше вынесены ключевые и подтверждённые тестами/заданием швы.

## 3. Тестовая культура (кратко)

### Организация

- Тесты разделены по проектам: `tests/QwenPlayground.Core.Tests` (основной объём), `tests/QwenPlayground.App.Tests` (ViewModel/UI-слой: `ChatProfilesEditorViewModelTests`, `TurnPanelTests`, и т.д.), `tests/QwenPlayground.Launcher.Tests` (`tests/` содержит 3 тестовых проекта).
- В `Core.Tests` много предметных файлов по подсистемам: агент/цикл (`AgentLoopTests`, `TurnPipelineTests`, `AgentRuntimeTests`), компакция/контекст (`ContextCompactorTests`, `ContextMaintenanceTests`, `CompactionPreviewTests`), память (`MemoryStore`/`MemoryLayer*`/`MemoryExtractor*`), сессии/настройки, mail/pigeon/qcp/mcp, инструменты и т.д. (см. перечень `tests/QwenPlayground.Core.Tests/*.cs`).
- Есть отдельные «guard»/инвариантные тесты (`ArchitectureGuardTests`, `LoopGuardTests`, `SubagentGuardsTests`) — небольшие, с поясняющими комментариями о мотивации/инцидентах.

### Что тестируют

- Детерминированную логику домена unit-тестами: FSM/оркестрация (`TurnPipelineTests`, `ContextMaintenanceTests`, `ChatStateMachineTests`), парсинг/форматирование, дедупликация, политики безопасности, сторы, сериализация.
- Поведение с подменёнными зависимостями через швы (делегаты/фабрики/корни каталогов/часы), без реального UI и без реальной LLM в обычных тестах.
- Архитектурные ограничения на структуру решения (Core не Windows/UI, Core не зависит от App, VM не владеют Core-сторами).

### Что осознанно не тестируют / ограничения

- Архитектурный guard фиксирует только выбранные правила (TFM/WindowsDesktop refs/ссылка Core→App/запрет 4 конкретных конструкторов в VM) — это не полный архитектурный анализ зависимостей.
- Часть тестов проверяет текст/паттерны в исходниках (`ArchitectureGuardTests`), а не семантику компиляции/графа типов.
- Есть комментарии о границах ответственности теста (например, `TurnPipelineTests` проверяет оркестрацию без реального LLM; в `SubagentGuardsTests` намеренно не проверяется поведение `spawn_subagent` в main дальше blacklist-проверки).

### Live-тесты против живого сервера

- Есть live-тесты, помеченные `[Collection("LiveProbes")]` и завязанные на локальный llama.cpp endpoint:
  - `tests/QwenPlayground.Core.Tests/IntuitionToolsLiveTests.cs:10-19,26-27,41-43` — пингует `http://localhost:8080/props`/`/slots`, при недоступности/неподходящей конфигурации делает early return (фактически skip по условию).
  - `tests/QwenPlayground.Core.Tests/LlmProbeClientSelfTests.cs:10-19,28-29,42-43` — аналогично, требует живой сервер и probe-slot (комментарий про `--slots 5`).
- Эти тесты выделены в отдельную xUnit-коллекцию, чтобы live-probe тесты не шли параллельно друг с другом.

### Изоляция данных

- Файловые тесты используют temp-каталоги (`Path.GetTempPath()` + GUID) и обычно чистят их в `Dispose`:
  - `ChatSessionsTests` — `_root = Path.Combine(Path.GetTempPath(), "qpw_sess_" + Guid)` (`tests/QwenPlayground.Core.Tests/ChatSessionsTests.cs:18,182-187`).
  - `MemoryLayerStoreTests` — temp dir (`tests/QwenPlayground.Core.Tests/MemoryLayerStoreTests.cs:6-8`).
  - `ContextBackupStoreTests` — temp root/sessions/backups (`tests/QwenPlayground.Core.Tests/ContextBackupStoreTests.cs:8-26`).
- Для контроля времени используется инъекция часов (`Func<DateTime>` / clock), например в heartbeat (`src/QwenPlayground.Core/Heartbeat/HeartbeatController.cs:31,46,57`; `tests/QwenPlayground.Core.Tests/HeartbeatControllerTests.cs:30-40`).
- Для LLM/инструментов используются фейковые completion-source/делегаты вместо реального сетевого клиента (`AgentLoopTests`, `TurnPipelineTests`, `ContextMaintenanceTests`).
- Для фоновых ошибок/статусов используются собирающие `Action`-делегаты (`List<string>`/счётчики), что делает проверки детерминированными.
