# Shoggoth

**Харнесс групповой работы LLM-агентов.** Группа Qwen-серверов
(OpenAI-совместимый `v1/chat/completions`) бросается на задачи через
агента-директора: он декомпозирует работу, ведёт канбан и спавнит
исполнителей. Человек — полноправный участник: может пушить задачи в канбан,
писать любому агенту и вмешиваться в любой процесс.

Всё состояние живёт в JSON-файлах и переживает рестарты. Никаких внешних БД.

## Ключевая идея

**Директор — обычный агент.** Отдельного «оркестратор-кода» нет: весь
менеджмент — это LLM-цикл с тулзами управления (`create_task`, `assign_task`,
`spawn_agent`, `review_branch`, `merge_branch`, …). Детерминированный код
рантайма занимается только надёжным и скучным: слоты и очереди генераций,
жизненный цикл агентов, персистентность, маршрутизация сообщений, guardrails.

Любой агент = профиль + тулзы. Директор, исполнитель, ревьюер — одна сущность.

## Возможности

- **Канбан с event sourcing** — действия человека, директора и агентов порождают
  одни и те же события; состояние перестраивается из журнала.
- **Профили агентов** — JSON в `config/profiles/`: системный промпт, тулзы,
  параметры семплера (temperature, top_p/k, penalties, seed, reasoning_effort),
  лимиты. Версионируются вместе с репозиторием.
- **Слоты и пул серверов** — несколько OpenAI-совместимых endpoint'ов, приоритеты
  (директор > persistent > one-shot), модель аренды слотов, `maxParallel`,
  отслеживание здоровья и fallback.
- **Git-сегрегация** — worktree на агента, ветка на задачу; два агента физически
  не могут перетереть файлы до слияния. Пробный мердж, merge-политики
  (`auto` / `director` / `human`), эскалация конфликтов человеку.
- **Живое наблюдение** — стриминг токенов и reasoning в реальном времени, чаты
  с агентами, дашборд загрузки серверов, журнал событий. Blazor Server + SignalR.
- **Workspace** — граф чатов: директор в центре, подчинённые ниже, панель
  закреплённых файлов, pan/zoom/drag.
- **Самосборка** — директор может пересобрать харнесс сам: квота тишины →
  снапшот исходников → `dotnet publish` → тест-гейт → атомарное переключение
  pointer'а → рестарт. При провале сборки/тестов старая версия продолжает
  работать. Watchdog подхватывает новую версию.
- **Руки агента** — файловые тулзы (read/write/edit/grep с капами и песочницей
  путей), shell с detach-режимом и PTY (ConPTY) для интерактивных процессов;
  автокаппинг крупного вывода в attachment'ы; все лимиты настраиваются
  (`config/tools.json`, UI «Настройки → Инструменты»).
- **Guardrails** — лимиты tool-вызовов на ход, глубина рекурсии спавна, watchdog
  на повторяющиеся вызовы, kill switch из UI, таймауты на генерации и тулзы.

## Архитектура

| Проект | Роль |
|---|---|
| `src/Shoggoth.Core` | Домен: модели, интерфейсы, сервисы, самосборка. Без зависимостей на infra/UI. |
| `src/Shoggoth.Infrastructure` | LLM-клиент (`v1/chat/completions`), JSON-хранилище, git CLI, process runner. |
| `src/Shoggoth.Host` | ASP.NET Core хост: композиционный корень, Blazor UI (канбан/агенты/чаты/workspace), API. |
| `tools/Shoggoth.Watchdog` | Надзиратель: запускает версию из pointer'а, перезапускает при краше, подхватывает самосборку. |
| `tools/Shoggoth.Launcher` | WPF-лаунчер: запуск/остановка, ручная пересборка, журнал, статус. |
| `tools/Shoggoth.Harness` | CLI smoke-сценарии (exit codes 0/1/2). |
| `tests/Shoggoth.Core.Tests` | Юнит-тесты + guard-тесты слоёв. |

```
┌──────────────────────────────────────────────────────┐
│ UI (Blazor): канбан, монитор агентов, чаты, дашборд │
├──────────────────────────────────────────────────────┤
│ Application Services:                                │
│   AgentRuntime, KanbanService, SlotManager,         │
│   GitService, EventLog, MessageRouter               │
├──────────────────────────────────────────────────────┤
│ Domain: Models (Task, Agent, Profile, Message,      │
│   Event), Interfaces (ILlmClient, ITool, IStore)    │
├──────────────────────────────────────────────────────┤
│ Infrastructure: OpenAI-compatible client,            │
│   JSON store, git CLI wrapper                       │
└──────────────────────────────────────────────────────┘
```

Правило: **домен ничего не знает про LLM, файлы и UI** — всё через интерфейсы.
Это даёт юнит-тесты домена без моков сети и диска (проверяется guard-тестами).

## Требования

- **.NET 10 SDK**
- **Windows** для лаунчера (WPF); хост кроссплатформенный
- **git** (сегрегация кода через worktree)
- Любой OpenAI-совместимый LLM-сервер (llama.cpp, vLLM, …)

## Быстрый старт

```bash
dotnet build
dotnet test tests/Shoggoth.Core.Tests
dotnet run --project src/Shoggoth.Host        # UI: http://localhost:5290
```

При первом запуске создаются дефолтные профили (`config/profiles/`) и
`config/servers.json` — укажите в нём адрес своего LLM-сервера (или через
Настройки в UI). `/health` — проверка живости, `/api/*` — HTTP API.

CLI smoke-сценарии харнесса (exit codes: 0 — PASS, 1 — FAIL, 2 — SKIP):

```bash
dotnet run --project tools/Shoggoth.Harness -- agent-turn
# сценарии: storage-roundtrip, scripted-llm, agent-turn, persistence, git-review-flow
```

## Production-режим (лаунчер + watchdog + самосборка)

```powershell
# 1. Собрать и задеплоить: run/<version> + pointer run/current.txt
powershell -File tools\bootstrap.ps1

# 2. Запустить лаунчер (GUI: Запустить/Остановить/Пересобрать/Журнал)
.\run\launcher\Shoggoth.Launcher.exe

#    Или watchdog напрямую (поднимет хост из pointer'а, перезапустит при краше):
.\run\watchdog\Shoggoth.Watchdog.exe --run-dir .\run
```

Самосборка (`rebuild_harness`, только директор): квота тишины (все агенты
отчитались) → снапшот исходников → `dotnet publish` в `run/<new-id>` →
тест-гейт → переключение pointer'а → запрос рестарта (маркер `restart.request`
+ exit 42). Watchdog поднимает новую версию. При провале сборки/тестов
pointer не переключается — старая версия продолжает работать. Если новая
версия крашится в цикле, watchdog откатывает pointer на последнюю стабильную
(прогон дольше healthy-окна; `run/last-good.txt`) и поднимает её.

## Конфигурация

- `config/profiles/*.json` — профили агентов (создаются при первом старте).
- `config/servers.json` — LLM-эндпоинты (id, baseUrl, model, maxParallel, priority).
- `config/repos.json` — репозитории для git-сегрегации (worktree на задачу/агента).
- `data/` — канбан, события, состояния агентов (переживают рестарт).
- Настройки хоста: `Shoggoth:ServerUrl`, `Shoggoth:DataDirectory`,
  `Shoggoth:ConfigDirectory`, `Shoggoth:RepoRoot`, `Shoggoth:WorkspaceDirectory`.

### Безопасность

- Хост слушает **localhost** (лаунчер ставит `ASPNETCORE_URLS=http://localhost:5080`).
  Не пробрасывайте порт наружу без reverse-proxy с аутентификацией.
- `Shoggoth:ApiKey` — если задан, все `/api/*` требуют ключ: заголовок
  `X-API-Key` или query-параметр `api-key`. Blazor UI работает через DI и ключом
  не пользуется.

## Тесты

440 юнит-тестов (xunit), включая guard-тесты слоёв (домен не ссылается на
infra/UI) и e2e-сценарии на скриптованном LLM без сети:

```bash
dotnet test
```

## Документация

- [DESIGN.md](DESIGN.md) — дизайн-док: архитектура, модель агентов, слоты,
  канбан, git-сегрегация, самосборка, исследовательские заметки.

Внутренняя документация — [docs/internal/](docs/internal/): исследования
соседних проектов ([research/](docs/internal/research/), по папке на проект)
и выполненные планы ([plans/](docs/internal/plans/)).

## Лицензия

[Apache License 2.0](LICENSE)
