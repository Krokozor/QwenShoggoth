# Самосборка и смена версии хоста · `build`

[Карта](../INDEX.md) · [Схема](../index.html#build) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/build.md) · [JSON 1](../graph/build-1.json) · [JSON 2](../graph/build-2.json)

Новая сборка получает собственный каталог и становится следующей запускаемой версией только после успешных тестов. Перед остановкой хоста инструмент повторно проверяет занятость всех проектов.

- **Владелец состояния** — RebuildService управляет сборкой и указателем версии, а WatchdogLoop хранит счётчик коротких запусков.
- **Вход** — RebuildTool вызывает RebuildAsync с токеном отмены, RebuildGate проверяет сессии и доски всех проектов.
- **Выход** — После успешной проверки RebuildResult содержит ID версии, а run/current.txt указывает каталог следующего запуска.
- **Правило** — Перед остановкой хоста RebuildTool повторно проверяет занятость всех проектов и при новой работе откладывает перезапуск.
- **Сбой или отмена** — Два неудачных прогона тестов дают запись FailedTests в журнале, указатель current.txt остаётся прежним.

**Интерфейсы**

- [ITool](../interfaces/ITool.md)
- [IProcessRunner](../interfaces/IProcessRunner.md)

**Рядом**

- [Запуск и смена проекта](project.md)
- [Канбан и история карточки](board.md)
- [От сообщения до хода агента](agent-turn.md)

## Участники

- **A** Инструмент · `RebuildTool`
- **B** Самосборка · `RebuildService`
- **C** Сборка и тесты · `IProcessRunner`
- **D** Версии и журнал · `run/`
- **E** Хост · `Shoggoth.Host`
- **F** Наблюдатель · `WatchdogLoop`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Вызов · Запросить самосборку\
`rebuild_harness → ExecuteAsync(argumentsJson, context, ct) → RebuildAsync(ct)` · `src/Shoggoth.Core/Tools/SelfBuild/RebuildTool.cs:28-47`

**02 · B → B** · Вызов · Исключить параллельную сборку\
`_rebuildLock.WaitAsync(TimeSpan.Zero, ct) → bool` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:65-86`

**03 · B → E** · Вызов · Проверить занятость проектов\
`QuotaSource() → RebuildGate.Check(AgentSupervisor, KanbanService) → GateResult` · `src/Shoggoth.Core/SelfBuild/RebuildGate.cs:15-46`

**04 · B → D** · Запись · Сохранить копию исходников\
`SnapshotCopier.Snapshot(_repoRoot, run/snapshots/{versionId})` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:140-154`

**05 · B → C** · Вызов · Собрать хост в новом каталоге\
`dotnet publish src/Shoggoth.Host/Shoggoth.Host.csproj -c Release -o run/{versionId}` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:156-167`

**06 · B → C** · Вызов · Проверить решение\
`dotnet test Shoggoth.slnx -c Release → ProcessResult` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:210-233`

**07 · B → C** · Особый случай · При провале повторить тесты\
`RunTestGateAsync(ct, attempt=2) · BuildStatus.FailedTests` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:169-193`

**08 · B → D** · Запись · Выбрать версию для запуска\
`VersionPointer.Write(RunDir, versionId) → Journal(versionId, BuildStatus.Deployed)` · `src/Shoggoth.Core/SelfBuild/RebuildService.cs:195-203`

**09 · A → E** · Событие · Повторно проверить занятость\
`CheckQuietQuota() → RestartRequest.Request(runDir) → Requested` · `src/Shoggoth.Core/Tools/SelfBuild/RebuildTool.cs:55-69`

**10 · E → F** · Событие · Сообщить о штатном перезапуске\
`RestartRequest.ExitCode = 42 · app.Lifetime.StopApplication()` · `src/Shoggoth.Host/Program.cs:631-639`

**11 · F → D** · Особый случай · При серии сбоев вернуть версию\
`WatchdogPolicy.Decide(…) → GiveUp · VersionPointer.Write(_runDir, lastGood)` · `src/Shoggoth.Core/SelfBuild/WatchdogLoop.cs:117-166`

## Связанные тесты

- Провал тестов, успешный повтор и отказ после двух прогонов `tests/Shoggoth.Core.Tests/SelfBuildTests.cs:516-582`
- Код 42 и маркер приводят к чтению нового указателя `tests/Shoggoth.Core.Tests/SelfBuildTests.cs:228-255`
- Возврат последней стабильной версии после ряда сбоев `tests/Shoggoth.Core.Tests/SelfBuildTests.cs:297-352`

## Методы C# в диапазонах шагов

- 01, 09 · [RebuildTool.ExecuteAsync · 38-70](../catalog/methods-6.md#method-122)
- 02 · [RebuildService.RebuildAsync · 65-86](../catalog/methods-6.md#method-119)
- 03 · [RebuildGate.Check · 17-48](../catalog/methods-6.md#method-118)
- 04, 05, 07, 08 · [RebuildService.RebuildCoreAsync · 125-203](../catalog/methods-6.md#method-120)
- 06 · [RebuildService.RunTestGateAsync · 210-234](../catalog/methods-6.md#method-121)
- 11 · [WatchdogLoop.RunAsync · 46-187](../catalog/methods-7.md#method-145)
