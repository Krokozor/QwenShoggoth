# Заметка-дизайн: QwenPlayground.Harness — headless-харнесс тестирования агента

Источник: `V:\QwenPlayground\tools\QwenPlayground.Harness` (проект `QwenPlayground.Harness.csproj`,
весь код — один файл `Program.cs`, ~610 строк). Зависит от `QwenPlayground.Core` (агентный цикл,
тулзы, память) и `QwenPlayground.App` (WPF-VM — для сценариев уровня «полный стек»).
TFM `net10.0-windows` (Windows-only, тянет WPF транзитивно).

Назначение (по `ARCHITECTURE.md:26`): «консольные сценарии против живого сервера». Это не
юнит-тесты (они живут в `tests/` на xUnit) и не CI-гейт — это ручной/скриптовый smoke-инструмент:
прогоняет реальные ходы агента против llama.cpp-сервера или встроенных фейков, печатает PASS/FAIL,
возвращает exit code. В `refactoring.md:1421` зафиксировано намерение: harness-сценарии требуют
живой LLM и намеренно вынесены из `dotnet test`.

---

## 1. Точка входа и жизненный цикл

### Структура

`Program.cs` — top-level statements, без DI-контейнера и без какой-либо инфраструктуры:

```csharp
Console.OutputEncoding = Encoding.UTF8;

var scenario = args.Length > 0 ? args[0] : "tool-list";
var endpoint = args.Length > 1 ? args[1] : "http://127.0.0.1:5001";

return scenario switch {
    "tool-list"       => await Scenarios.ToolList(endpoint),
    "write-read"      => await Scenarios.WriteRead(endpoint),
    "continue-thought"=> await Scenarios.ContinueThought(endpoint),
    "self-rebuild"    => await Scenarios.SelfRebuild(),
    "vm-probe"        => Scenarios.VmProbe(),
    "prompt-dump"     => Scenarios.PromptDump(),
    "cancel-continue" => await Scenarios.CancelContinue(),
    "memory-smoke"    => await Scenarios.MemorySmoke(endpoint),
    "rollback-400"    => await Scenarios.RollbackAfter400(),
    _ => Usage(scenario)   // exit 2
};
```

Всё — один `static class Scenarios` с методом на сценарий. Никакого базового класса,
общей обвязки кроме двух хелперов (`Run(...)` и `CreateProjectDir/Cleanup`).

### Что инициализируется

Ничего «сервисного» на старте. Инициализация отложенная и по-сценарная:

- **Настройки** — синглтон `AppSettings.Get()` (`SettingsStore<AppSettings>`, паттерн NekoBot):
  лениво читает `settings.json` от корня воркспейса (`SelfBuildPaths.WorkspaceRoot`,
  `SettingsInfrastructure.cs:260-268`). Сценарии **мутируют его в памяти** —
  `AppSettings.Get().Endpoint = endpoint; AppSettings.Get().ProjectRoot = root;`
  (`Program.cs:364-365`) — и **не сохраняют** на диск. Это возможно потому, что
  `AgentLoop` читает конфиг сам в начале хода (pull-модель, `AgentLoopRequest.cs:13-17`):
  endpoint/семплер/лимиты не протаскиваются параметрами.
- **ToolRegistry** — `new ToolRegistry()` без аргументов: рефлексия по `[Tool]`-классам
  сборки Core (`ToolRegistry.cs:44-49`). Все встроенные тулзы (glob, write_file, shell, ...)
  регистрируются автоматически.
- **Временная папка проекта** — `CreateProjectDir(...)`: `%TEMP%\qwen_harness_<guid>`
  с набором файлов-фикстур; удаляется в `Cleanup` после сценария (`Program.cs:436-458`).
- **LLM-клиент** — создаётся внутри `AgentLoop` на каждый ход:
  `request.CompletionSourceFactory?.Invoke(endpoint) ?? new LlmCompletionClient(endpoint)`
  (`AgentLoop.cs:83`). Харнесс фабрику не подменяет — работает с живым сервером.
- **Виртуальный сервер** (только `cancel-continue` и `rollback-400`) — `HttpListener`
  на свободном порту, см. раздел 3.
- **MainViewModel** (только `vm-probe`, `rollback-400`, `cancel-continue`) — WPF-VM
  конструируется headless: окно не показывается, `Application.Current` не нужен
  (все обращения к нему null-safe). Это возможно, потому что csproj ссылается на
  `QwenPlayground.App` (UseWPF=true) и таргетит `net10.0-windows`.

### Жизненный цикл процесса

Линейный: аргументы → выбор сценария → сценарий делает всё сам (создаёт фикстуры,
крутит цикл, ассертит, чистит) → `return exitCode`. Exit codes: **0** — PASS,
**1** — FAIL, **2** — неизвестный сценарий / SKIP (условия, при которых прогон бессмысленен:
`continue-thought`, если модель закрыла мысль раньше лимита; `rollback-400`, если контекст пуст).

---

## 2. Агентный цикл без UI

### Кто вызывает AgentLoop

Два уровня, в зависимости от сценария:

**Прямой вызов (tool-list, write-read, continue-thought).** Харнесс сам конструирует
`AgentLoop` и потребляет `IAsyncEnumerable<AgentEvent>`:

```csharp
var loop = new AgentLoop(new ToolRegistry());
await foreach (var agentEvent in loop.RunAsync(new AgentLoopRequest {
    Conversation = conversation,          // ChatLog с одним user-сообщением
    Generation   = new GenerationOptions { MaxTokens = 2048 },
    MaxIterations = 6,
    CancellationToken = timeout.Token     // CTS на 4 минуты
})) { switch (agentEvent) { ... } }
```

`Run()` (`Program.cs:360-434`) — switch по типам событий: печатает reasoning/content
(`AssistantMessageEvent`), считает старты тулзов (`ToolCallStartedEvent` → `trace.ToolCallsStarted++`),
печатает результаты (`ToolCallFinishedEvent`), nag-сообщения (`NagEvent`), фиксирует финал
(`AgentDoneEvent`/`AgentErrorEvent` → `trace.Finished = true`). Для сценариев, где события
не нужны, есть `Drain()` — пустой `await foreach` (`Program.cs:132-137`).

Полный набор событий (`Agent/AgentEvent.cs`): `TokenEvent`, `AssistantMessageEvent`,
`ToolCallStartedEvent`, `ToolCallFinishedEvent`, `NagEvent`, `AgentDoneEvent`,
`RestartPendingEvent`, `AgentErrorEvent`. Харнесс `TokenEvent` не обрабатывает (токены
не печатает) — остальное всё.

**Полный стек через VM (vm-probe, rollback-400, cancel-continue).** Конструируется
`MainViewModel` (композиционный корень `Main` → `TurnPipeline` → `AgentLoop`), ход
запускается командой `vm.Chat.SendCommand.Execute(null)`, состояние опрашивается
через `WaitCondition` (poll 50 мс по таймауту). Здесь работает весь боевой путь:
FSM (`ChatStateMachine`), бюджет-проверка контекста, профили, компакция, memory-surfacer.
`TurnPipeline` — тот же оркестратор, что и в GUI (`TurnPipeline.cs:105 RunTurnAsync`,
`:177 RunCoreAsync`); харнесс отличается только тем, что вместо UI-пузырей — консольный вывод.

### Что делает AgentLoop внутри (кратко, для контекста)

`AgentLoop.RunAsync` (`Agent/AgentLoop.cs:38`): итерации «рендер промпта
(`QwenChatTemplate.Render`) → стриминг через `LlmCompletionClient` (нативный `/completion`,
SSE-стиль) → парсинг (`QwenOutputParser.ParseAssistant`) → если есть tool_calls —
исполнение через `ToolRegistry.ExecuteDetailedAsync` + tool-сообщение в разговор →
повтор». Завершение: ответ без tool_calls → `AgentDoneEvent`; исчерпан `MaxIterations`
→ `AgentErrorEvent`. Внутри — loop-guard (дедуп tool-вызовов), nag-механика,
автокаппинг больших выводов тулзов. Харнесс ни во что из этого не вмешивается —
проверяет поведение «как есть».

---

## 3. Что с LLM: живой сервер или фейк?

**По умолчанию — живой.** Сценарии `tool-list`, `write-read`, `continue-thought`,
`memory-smoke` ходят в реальный llama.cpp-сервер по адресу из `args[1]`
(дефолт `http://127.0.0.1:5001`). Клиент — `LlmCompletionClient`: нативный `/completion`
(стрим `data: {...}`), `/tokenize` для точного подсчёта prompt-токенов
(`Inference/LlmCompletionClient.cs:70,109,227`). Tool-вызовы **не скриптуются** —
модель должна сама решить вызвать тулз; харнесс проверяет следствие.

**Фейк — два сценария со встроенным HTTP-сервером.** Паттерн один: `TcpListener` на
порт 0 → узнать свободный порт → освободить → `HttpListener` с этим префиксом
(`Program.cs:260-263`, `465-468`). Сервер — `Task.Run` с циклом `GetContextAsync`.

### `rollback-400` (`Program.cs:258-358`)

Фейк отвечает **400** на `/completion` (`{"error":{"message":"Bad Request"}}`),
на всё остальное — 404. Цель — не LLM, а поведение FSM/команд: проверить, что после
HTTP-ошибки чат не залипает (`IsGenerating` сбрасывается), кнопка Rollback доступна
и откат выполняется. Тело 400 не совпадает с сигнатурой context-overflow, поэтому
клиент кидает обычный `HttpRequestException` — это и моделируется.

### `cancel-continue` (`Program.cs:463-589`)

Фейк скриптован по путям:

- `/tokenize` → `{"tokens":[]}`;
- `/api/extra/tokencount` → `{"value":0}`;
- `/v1/completions` → SSE-стрим: на каждый запрос свой набор чанков
  (`requestNo == 1` → `"Hello ", "world ", "one "`, иначе → `"two ", "three ", "four "`),
  между чанками `Task.Delay(300)` — чтобы успеть отменить генерацию посередине,
  в конце `data: [DONE]`.

Сценарий: отправить → дождаться `IsGenerating` → отменить (`CancelCommand`) →
проверить, что `ContinueCommand` доступна → продолжить → снова отменить → ассертить,
что второй кусок **начинается с первого и длиннее его** (корректность склейки
прерванного ответа).

> **Находка (антипаттерн для нас):** клиент бьёт в `/completion`, а фейк обслуживает
> `/v1/completions` — не совпадает. При текущем `LlmCompletionClient` запрос получит 404,
> и сценарий, вероятно, уже не проходит (в `Usage` он не перечислен среди доступных —
> в отличие от пяти «живых»). Урок: контракт фейка должен быть привязан к реальному
> клиенту (тот же URL/формат), иначе сценарий тихо деградирует. В скриптованных
> фейках лучше переиспользовать код клиента или хотя бы константы путей.

### Скриптование на уровне юнит-тестов (для сравнения)

Настоящее скриптование ответов живёт не в харнессе, а в
`tests/QwenPlayground.Core.Tests/AgentLoopTests.cs`: шов `AgentLoopRequest.CompletionSourceFactory`
(`AgentLoopRequest.cs:107`) подменяет клиента на `ScriptedCompletionSource : ICompletionSource` —
очередь «сырых» ответов (разметка Qwen-шаблона), каждый выдаётся двумя чанками,
плюс флаги `GateSecondChunk` (детерминированная отмена посреди стрима) и `AbortStream`
(имитация обрыва сервером). Tool-вызовы скриптуются не в источнике, а **в парсере**:
ответ модели содержит tool-call-разметку → цикл дёргает `ToolExecutor`-подставку.
Для Shoggoth это хороший референс: шов на уровне интерфейса источника завершений
(`ICompletionSource`), а не моки HTTP.

---

## 4. Сценарии прогонов

| Сценарий | LLM | Уровень | Что проверяет |
|---|---|---|---|
| `tool-list` | живой | AgentLoop напрямую | Агент вызывает тулз (glob) по просьбе пользователя и доводит ход до конца |
| `write-read` | живой | AgentLoop напрямую | Side-effect: агент реально создаёт файл с нужным содержимым |
| `continue-thought` | живой | AgentLoop напрямую | Обрыв мысли по лимиту токенов и корректное продолжение (prefill) |
| `memory-smoke` | живой | Memory-подсистема | Классификация фактов + реколл с rerank на живом сервере |
| `self-rebuild` | нет | SelfBuildService | `dotnet build` + тест-гейт проходят, журнал пишется, рестарт-запрос создаётся |
| `vm-probe` | нет | MainViewModel (headless) | Команды VM (Edit/Rollback/InspectPrompt/Copy/Continue) корректно рассчитывают CanExecute |
| `prompt-dump` | нет | QwenChatTemplate | Рендер промпта с tool-определениями — ручной осмотр сборки промпта |
| `cancel-continue` | фейк | MainViewModel (headless) | Отмена генерации и продолжение со склейкой (см. находку выше — вероятно, сломан) |
| `rollback-400` | фейк (400) | MainViewModel (headless) | После HTTP-ошибки FSM не залипает, откат сообщения доступен и выполняется |

Кратко по каждому:

- **tool-list** (`Program.cs:45-56`): фикстура — temp-каталог с `readme.txt` и `src/main.cs`;
  user-промпт «перечисли файлы через glob-тул и кратко скажи, что нашёл». Ассерт —
  `trace.ToolCallsStarted >= 1 && trace.Finished`.
- **write-read** (`Program.cs:58-71`): промпт «создай hello.txt с точным текстом
  *agent was here* через write_file». Ассерт — файл существует и содержит строку.
  Самый надёжный тип ассерта: проверка внешнего side-effect'а, а не поведения модели.
- **continue-thought** (`Program.cs:73-130`): фаза 1 — генерация с `MaxTokens=40`,
  `MaxIterations=1`; если `ThinkingClosed` уже true — SKIP (exit 2, мысль закрылась
  слишком рано). Фаза 2 — `ContinueLastAssistant=true`, `MaxTokens=1024`: цикл
  рендерит историю + префилл `continued.ToRawOutput()` и дописывает мысль.
  Ассерт — reasoning стал длиннее, сохраняет префикс первой фазы, `ThinkingClosed`.
- **memory-smoke** (`Program.cs:192-251`): временный `MemoryStore`; три факта
  классифицируются `MemoryClassifier.EnrichAsync` (логит-пробы через endpoint),
  затем диалоговый вектор прогоняется через `MemoryRecall.RecallAsync` дважды
  (без rerank и с rerank). Ассерт — оба прогона непусты и top-1 rerank входит в pass-1.
  Боевое `memories/` не трогается (временная папка, удаление в finally-стиле).
- **self-rebuild** (`Program.cs:139-157`): `SelfBuildService.BuildNextAsync` —
  полный `dotnet build` приложения в `run/<id>` + тест-гейт (`dotnet test`,
  `Category!=Live`, один flaky-ретрай). Ассерт — exit code сборки 0; затем
  `RequestRestart(id)` и проверка последней записи журнала.
- **vm-probe** (`Program.cs:159-172`): конструирует `MainViewModel`, добавляет
  assistant-сообщение и печатает `CanExecute` шести команд. Без ассертов —
  дымовой осмотр проводки команд (регрессия после рефакторингов VM).
- **prompt-dump** (`Program.cs:174-184`): рендерит `QwenChatTemplate.Render` для
  system+user и полного набора tool-определений, печатает промпт. Ручной инструмент
  отладки шаблона.
- **cancel-continue** (`Program.cs:463-589`): см. раздел 3.
- **rollback-400** (`Program.cs:258-358`): см. раздел 3. Дополнительно ловит через
  `PropertyChanged` момент сброса `IsGenerating` и фиксирует, доступна ли в этот
  миг команда Rollback (регрессия «кнопка остаётся серой навсегда»).

---

## 5. Как проверяются результаты

Общая механика: **exit code + консольный PASS/FAIL**, без тест-фреймворка.

- Каждый сценарий возвращает `int` (0/1/2) — пригодно для обёрток/CI-скриптов.
- Ассерт-функции передаются в `Run(...)` как `Func<Trace, bool>`; `Trace` —
  микросчётчик (`ToolCallsStarted`, `Finished`). Для `write-read` ассерт читает
  файловую систему напрямую.
- **Диагностика при провале**: если ассерт не прошёл, `Run()` печатает последний промпт
  и raw-вывод модели из `message.Generation` (`Program.cs:420-431`) — то есть
  в провале сразу видно, что именно ответила модель. Это хорошая практика:
  ассерт + автоматический снимок контекста/ответа.
- Инварианты, которые ассертятся в сумме:
  - факт вызова тулза (событие `ToolCallStartedEvent`);
  - внешний side-effect (созданный файл, его содержимое);
  - свойства текста (reasoning вырос и сохранил префикс; продолжение — суперфикс прерванного);
  - состояние FSM/команд (CanExecute в момент сброса `IsGenerating`);
  - непустота выборок и членство (memory recall).
- Слабые места, которые стоит знать при заимствовании паттернов:
  - `trace.Finished` ставится и на `AgentDoneEvent`, и на `AgentErrorEvent` —
    ассерт `ToolCallsStarted >= 1 && Finished` пройдёт даже на ходу, упавшем в ошибку,
    если тулз успел стартовать. Для жёсткого гейта нужно различать done/error.
  - `rollback-400` вообще без ассертов (всегда exit 0) — это диагностический сценарий,
    а не гейт.
  - Зависимость от живой модели: `tool-list`/`write-read` могут флакаться на
    слабых моделях (не позвали тулз) — это цена «настоящего» прогона.

Юнит-уровень отдельно: `tests/QwenPlayground.Core.Tests` (xUnit) покрывает `AgentLoop`
на скриптованном источнике — харнесс их не дублирует, а проверяет то, что юнитами
не проверяется: интеграцию с реальным сервером и реальные side-effects.

---

## 6. Как запускать

```powershell
# из корня репозитория
dotnet run --project tools/QwenPlayground.Harness -- <scenario> [endpoint]

# примеры
dotnet run --project tools/QwenPlayground.Harness -- tool-list
dotnet run --project tools/QwenPlayground.Harness -- write-read http://192.168.1.50:5001
dotnet run --project tools/QwenPlayground.Harness -- memory-smoke
dotnet run --project tools/QwenPlayground.Harness -- rollback-400   # сервер не нужен
dotnet run --project tools/QwenPlayground.Harness -- vm-probe       # сервер не нужен
```

- **Аргументы**: `args[0]` — имя сценария (дефолт `tool-list`); `args[1]` — endpoint
  llama.cpp-сервера (дефолт `http://127.0.0.1:5001`). Больше аргументов нет.
- **Конфигов у харнесса нет**: выбор сценария — argv; всё остальное берётся из
  `settings.json` воркспейса (endpoint/семплер/лимиты), но сценарии перетирают
  `Endpoint`/`ProjectRoot` в памяти. Файл настроек читается лениво один раз за процесс
  (`SettingsStore<T>.Get`), запись не производится.
- **Требования**: Windows (TFM `net10.0-windows`, WPF-ссылка); для «живых» сценариев —
  поднятый llama.cpp-совместимый сервер (нативный `/completion` + `/tokenize`);
  для `memory-smoke` — сервер, capable к логит-пробам (классификация идёт через
  `LlmProbeClient` к тот же endpoint).
- **Exit codes**: 0 — PASS, 1 — FAIL, 2 — неизвестный сценарий или SKIP.
- Сборка: обычный `dotnet build tools/QwenPlayground.Harness`; готовый exe —
  `bin/<cfg>/net10.0-windows/QwenPlayground.Harness.exe`.

---

## 7. Что брать для Shoggoth (и что не брать)

**Брать:**

1. **Форма «один файл + argv-диспетчер + exit codes».** Для smoke-харнесса мультиагентной
   системы этого достаточно: сценарий = метод, фикстура = временная папка, результат = код возврата.
   Не нужен тест-фреймворк, пока проверок мало; xUnit-слой добавляется позже для чистого ядра.
2. **Шов на уровне интерфейса источника завершений.** У QwenPlayground это
   `ICompletionSource` + `CompletionSourceFactory` в реквесте цикла: юнит-тесты подсовывают
   скриптованный источник, харнесс — живой. Для Shoggoth аналог: интерфейс над
   `v1/chat/completions` (стрим + usage), фабрика инжектится в агентный цикл; фейк —
   очередь ответов в память-реализации. Это лучше HTTP-моков: контракт цикла отделён от транспорта.
3. **Ассерт по внешнему эффекту, а не по поведению модели.** Проверка «файл создан
   с нужным текстом» устойчивее проверки «модель повела себя правильно». Для канбана
   Shoggoth: «задача перешла в колонку X», «артефакт Y появился в JSON-хранилище».
4. **Событийный поток как единственный способ наблюдения.** `IAsyncEnumerable<AgentEvent>`
   потребляет и UI, и харнесс одинаково. У Shoggoth тот же приём даёт supervisor-наблюдение
   за агентами и headless-прогон без переделки цикла: «кто потребляет события — не важен».
5. **Снимок диагностики при провале** (последний промпт + raw-ответ из `GenerationInfo`).
   Дёшево и очень помогает при разборе флаки-прогонов.
6. **Встроенный фейк-сервер для негативных путей** (HttpListener на свободном порту):
   400/обрыв стрима/медленный стрим эмулируются без внешних зависимостей.
7. **Pull-модель настроек**: цикл читает конфиг из синглтона в начале хода, сценарии
   мутируют его in-memory. Для мультиагентки это опаснее (глобал на всех агентов) —
   лучше явный конфиг-объект на агента, но идею «фиксация профиля на ход» стоит перенять.

**Не брать / исправить:**

- **Глобальный синглтон настроек** как канал конфигурации — в мультиагентной системе
  агенты должны получать конфиг через DI/параметры, иначе сценарии будут гоняться за
  общее состояние (у QwenPlayground это безопасно только потому, что агент один и
  харнесс однопоточен).
- **Рассинхрон фейка и клиента** (`/v1/completions` vs `/completion`): контракт фейка
  должен выводиться из того же места, что и URL клиента (константы/тот же билдер запроса),
  иначе сценарии тихо протухают. В Shoggoth: фейкать на уровне `ICompletionSource`,
  а не HTTP-перехватчиком, либо генерировать пути из одного источника.
- **`Finished` на ошибке как на успехе**: в ассертах различать `AgentDoneEvent` и
  `AgentErrorEvent`, иначе зелёный прогон может маскировать падение хода.
- **Зависимость от WPF-VM в харнессе** (сценарии `vm-probe`/`rollback-400` тянут всю
  App-сборку): для Shoggoth (ASP.NET Core, без UI) харнесс должен зависеть только от
  ядра — «полный стек» тогда эмулируется вызовом того же оркестратора, что и HTTP-эндпоинт.

---

## Приложения: ключевые файлы

| Что | Где |
|---|---|
| Харнесс (весь) | `tools/QwenPlayground.Harness/Program.cs` |
| csproj (ссылки Core+App, net10.0-windows) | `tools/QwenPlayground.Harness/QwenPlayground.Harness.csproj` |
| Агентный цикл | `src/QwenPlayground.Core/Agent/AgentLoop.cs` |
| События цикла | `src/QwenPlayground.Core/Agent/AgentEvent.cs` |
| Реквест цикла (шов CompletionSourceFactory) | `src/QwenPlayground.Core/Agent/AgentLoopRequest.cs` |
| Оркестрация хода (UI-путь) | `src/QwenPlayground.Core/Agent/TurnPipeline.cs` |
| LLM-клиент (/completion, /tokenize) | `src/QwenPlayground.Core/Inference/LlmCompletionClient.cs` |
| Настройки (синглтон, settings.json) | `src/QwenPlayground.Core/Settings/SettingsStore.cs`, `SettingsInfrastructure.cs` |
| Реестр тулзов (рефлексия [Tool]) | `src/QwenPlayground.Core/Tools/ToolRegistry.cs` |
| Память: классификация/реколл | `src/QwenPlayground.Core/Memory/MemoryClassifier.cs`, `MemoryRecall.cs` |
| Самосборка (build+test gate) | `src/QwenPlayground.Core/SelfBuild/SelfBuildService.cs` |
| Скриптованный источник в юнит-тестах | `tests/QwenPlayground.Core.Tests/AgentLoopTests.cs` |