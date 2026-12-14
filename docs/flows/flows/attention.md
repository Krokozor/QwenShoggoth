# Сигналы внимания и восстановление · `attention`

[Карта](../INDEX.md) · [Схема](../index.html#attention) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/attention.md) · [JSON 1](../graph/attention-1.json) · [JSON 2](../graph/attention-2.json)

Отчёт об ответе и уведомление оператора имеют разные условия. Решение о показе сигнала хранится в событии agent.final_report, поэтому восстановление по журналу воспроизводит живой буфер, а не пересчитывает его по текущему состоянию потомков.

- **Владелец состояния** — AttentionService хранит до 50 сигналов проекта, браузер хранит отметки прочтения по AgentId в localStorage.
- **Вход** — При работе вызывается Record, при восстановлении Restore читает из IEventLog события AgentFinalReport, DecisionAsked и AgentTurnFailed.
- **Выход** — GET /ui/attention возвращает массив сигналов с ID и именем агента, типом сигнала, временем и фрагментом текста.
- **Правило** — При активном потомке сигнал FinalReport пропускается, а в событии сохраняется signal=false. Restore создаёт сигнал при signal=true; записи старого журнала без поля показываются как раньше.
- **Сбой или отмена** — Если разбор данных события вызывает JsonException, Restore пропускает запись и продолжает чтение журнала.

**Интерфейсы**

- [IEventLog](../interfaces/IEventLog.md)

**Рядом**

- [Поручение и возврат отчёта](delegation.md)
- [Повтор, отмена и завершение хода](retry-policy.md)
- [Вопрос директора и ответ человека](human.md)

## Участники

- **A** Источники · `AgentSupervisor · Kanban`
- **B** Журнал проекта · `FileEventLog`
- **C** Буфер сигналов · `AttentionService`
- **D** Сервер · `Program.cs`
- **E** Браузер · `attention.js`
- **F** Прочитано · `localStorage`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Запись · Сохранить отчёт\
`RouteFinalText → AgentFinalReport · {agent, report, signal}` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1930-1944`

**02 · A → A** · Вызов · Проверить активность потомков\
`HasActiveDescendant(AgentId id) → bool` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1889-1913`

**03 · A → C** · Событие · Если потомки свободны\
`Record(agentId, AttentionSignalKind.FinalReport, text, finalReport.Timestamp)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1945-1954`

**04 · A → C** · Событие · Если задан вопрос человеку\
`DecisionAsked → Record(agentId, Question, request.Questions[0].Question, asked.Timestamp)` · `src/Shoggoth.Core/Board/HumanDecisions.cs:111-122`

**05 · A → C** · Событие · При сообщении об ошибке\
`AgentTurnFailed → Record(agentId, Failure, outcome.Error, turnFailed.Timestamp)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2080-2101`

**06 · C → C** · Запись · Обновить буфер проекта\
`Record(agentId, kind, text, ts) → Add(agentId, kind, ts, text, notify) → AttentionItem` · `src/Shoggoth.Core/Events/AttentionService.cs:53-145`

**07 · D → C** · Вызов · При запуске создать буфер\
`new AttentionService() → Restore(IEventLog events)` · `src/Shoggoth.Host/Program.cs:386-399`

**08 · B → C** · Ответ · Восстановить сохранённые события\
`Read() → AgentFinalReport / DecisionAsked / AgentTurnFailed` · `src/Shoggoth.Core/Events/AttentionService.cs:62-111`

**09 · C → C** · Особый случай · Подавление сохраняется в событии\
`FinalReportPayload(Agent, Report, Signal) → Add при Signal != false` · `src/Shoggoth.Core/Events/AttentionService.cs:70-80`

**10 · E → D** · Вызов · Раз в 4 секунды запросить данные\
`GET /ui/attention · fetch → JSON` · `src/Shoggoth.Host/wwwroot/attention.js:433-441`

**11 · D → E** · Ответ · Вернуть сигналы проекта\
`Attention.Items → [{agent, name, kind, ts, snippet}]` · `src/Shoggoth.Host/Program.cs:910-935`

**12 · F → E** · Ответ · Отфильтровать прочитанное\
`latestByAgent() · latest[id].ts > (seen[id] || 0)` · `src/Shoggoth.Host/wwwroot/attention.js:339-349`

**13 · E → F** · Запись · В открытом чате отметить сразу\
`refresh() → markSeen(id) → seenMap()` · `src/Shoggoth.Host/wwwroot/attention.js:409-429`

**14 · E → F** · Запись · Отметить прочитанным\
`markSeen(agentId) → shoggoth.attention-seen-v1` · `src/Shoggoth.Host/wwwroot/attention.js:460-489`

## Связанные тесты

- Живой путь при отсутствии, простое и занятости исполнителя; решение о показе сохраняется в событии. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:173-223`
- Отдельная проверка восстановления из искусственного журнала с повреждённой записью. `tests/Shoggoth.Core.Tests/AttentionServiceTests.cs:49-90`
- Сохранённый пример карточки воспроизводит результат TaskAttention отдельно от буфера. `tests/Shoggoth.Host.Tests/AttentionCaseTests.cs:42-56`

## Методы C# в диапазонах шагов

- 01, 03 · [AgentSupervisor.RouteFinalText · 1930-2019](../catalog/methods-2.md#method-24)
- 02 · [AgentSupervisor.HasActiveDescendant · 1889-1913](../catalog/methods-1.md#method-17)
- 04 · [KanbanService.AskHuman · 106-125](../catalog/methods-4.md#method-73)
- 05 · [AgentSupervisor.NotifySpawnerOfFailure · 2046-2107](../catalog/methods-1.md#method-19)
- 06 · [AttentionService.Add · 122-137](../catalog/methods-2.md#method-35)
- 06 · [AttentionService.Record · 58-59](../catalog/methods-2.md#method-36)
- 06 · [AttentionService.Snippet · 141-145](../catalog/methods-3.md#method-38)
- 06, 08, 09 · [AttentionService.Restore · 66-120](../catalog/methods-2.md#method-37)
