# Shoggoth

Харнесс групповой работы агентов: группа Qwen-серверов (`v1/chat/completions`)
бросается на задачи через агента-директора, который управляет канбаном.
Дизайн — [DESIGN.md](DESIGN.md).

## Структура

| Проект | Роль |
|---|---|
| `src/Shoggoth.Core` | Домен: модели, интерфейсы, сервисы, самосборка. Без зависимостей на infra/UI, не-Windows TFM. |
| `src/Shoggoth.Infrastructure` | LLM-клиент (v1/chat/completions), JSON-хранилище, git CLI, process runner. |
| `src/Shoggoth.Host` | ASP.NET Core хост: композиционный корень, Blazor UI (канбан/агенты/чаты), API. |
| `tools/Shoggoth.Watchdog` | Надзиратель: запускает версию из pointer, перезапускает при краше, подхватывает самосборку. |
| `tools/Shoggoth.Launcher` | WPF-лаунчер: запуск/остановка, ручная пересборка, журнал, статус (аналог QP Launcher). |
| `tools/Shoggoth.Harness` | CLI smoke-сценарии (exit codes 0/1/2). |
| `tests/Shoggoth.Core.Tests` | Юнит-тесты + guard-тесты слоёв. |

## Сборка и запуск (dev)

```bash
dotnet build
dotnet test tests/Shoggoth.Core.Tests
dotnet run --project src/Shoggoth.Host        # UI: http://localhost:xxxx, /health, /api/*
dotnet run --project tools/Shoggoth.Harness -- agent-turn
```

## Production-режим (лаунчер + watchdog + самосборка)

```powershell
# 1. Собрать и задеплоить: run/<version> + pointer run/current.txt
powershell -File tools\bootstrap.ps1

# 2. Запустить лаунчер (GUI: Запустить/Остановить/Пересобрать/Журнал)
.\run\launcher\Shoggoth.Launcher.exe

#    Или watchdog напрямую (поднимет хост из pointer, перезапустит при краше):
.\run\watchdog\Shoggoth.Watchdog.exe --run-dir .\run
```

Самосборка (`rebuild_harness`, только директор): квота тишины (все агенты
отчитались) → снапшот исходников → `dotnet publish` в `run/<new-id>` →
тест-гейт → переключение pointer → запрос рестарта (маркер `restart.request`
+ exit 42). Watchdog поднимает новую версию. При провале сборки/тестов
pointer не переключается — старая версия продолжает работать.

## Конфигурация

- `config/profiles/*.json` — профили агентов (создаются при первом старте).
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