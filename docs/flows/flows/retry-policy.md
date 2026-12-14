# Повтор, отмена и завершение хода · `retry`

[Карта](../INDEX.md) · [Схема](../index.html#retry) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/retry.md) · [JSON 1](../graph/retry-1.json) · [JSON 2](../graph/retry-2.json)

Клиент повторяет отдельный запрос при сбое до первых данных. Супервайзер отдельно решает, запускать ли цикл заново после ошибки сервера или таймаута аренды.

- **Владелец состояния** — AgentSupervisor ведёт счётчик повторов хода, AgentSession хранит флаг WaitingForSlot и последнюю ошибку.
- **Вход** — CanRetryTurn сверяет число повторов и время первого повтора со снапшотом политики, снятым на старте принятого хода.
- **Выход** — RunTurnAsync возвращает TurnOutcome с результатом хода, статистикой, ошибкой или признаком отмены.
- **Правило** — Снапшот политики снимается на старте принятого хода (issue #51): смена настроек в UI действует со следующего хода, текущий идёт в стабильном наборе.
- **Сбой или отмена** — При отмене во время паузы WaitingForSlot сбрасывается, а TurnOutcome.Canceled получает значение true.

**Интерфейсы**

- [ILlmClient](../interfaces/ILlmClient.md)
- [IAgentStore](../interfaces/IAgentStore.md)
- [IEventLog](../interfaces/IEventLog.md)

**Рядом**

- [Выбор модели и срок аренды слота](slot-manager.md)
- [От запроса агента до ответа модели](inference.md)
- [Поток ответа в чате](live.md)

## Участники

- **A** Настройки · `Settings.razor`
- **B** Параметры хоста · `HostRuntimeOptions`
- **C** Супервайзер · `AgentSupervisor`
- **D** Цикл · `AgentLoop`
- **E** Сессия · `AgentSession`
- **F** Подписчики · `LiveHub`
- **G** Повтор запроса · `RetryingLlmClient`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · A → B** · Запись · Сохранить политику\
`HostOptions.RetryMode, RetryMaxAttempts, RetryBackoffBaseMs, RetryBackoffMaxMs, PersistentRetryMaxMinutes` · `src/Shoggoth.Host/Components/Pages/Settings.razor:2799-2812`

**02 · C → D** · Вызов · Начать попытку\
`_loop.RunAsync(request, linkedCts.Token) → IAsyncEnumerable<AgentEvent>` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1538-1546`

**03 · G → G** · Особый случай · При сетевом сбое до данных\
`RetryingLlmClient.StreamAsync → MoveNextAsync() · IsRetryable(exception, cancellationToken)` · `src/Shoggoth.Core/Llm/RetryingLlmClient.cs:30-87`

**04 · D → C** · Особый случай · При переполнении контекста\
`LlmHttpStatusException.IsContextOverflow → ForceCompactAsync(session, linkedCts.Token, migrator)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1575-1585`

**05 · C → B** · Вызов · Можно ли повторить ход\
`IsRetryableTurnError(Exception) → CanRetryTurn(int attempts, DateTimeOffset? startedAt, RetryPolicySnapshot)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1769-1802`

**06 · C → E** · Событие · Если повтор разрешён\
`SetWaitingForSlot(true) → SessionsChanged → Task.Delay(TurnRetryBackoff(serverRetries, retryPolicy), linkedCts.Token)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1583-1611`

**07 · C → F** · Событие · Что доступно интерфейсу\
`SessionsChanged → LiveHub.OnSessionsChanged() → RaiseChanged()` · `src/Shoggoth.Host/LiveHub.cs:179-192`

**08 · C → C** · Вызов · Если человек отменил ход\
`CancelTurn(AgentId id) → bool · CancellationTokenSource.Cancel()` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:2204-2221`

**09 · D → C** · Ответ · Если цикл вернул результат\
`AgentDoneEvent → TurnOutcome.FinalText · AgentErrorEvent → TurnOutcome.Error` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1560-1576`

**10 · C → E** · Запись · При успешном ответе\
`RouteFinalText(session, text, suppressPush, isUserTurn) → FinalTextRoute` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1921-1952`

**11 · C → C** · Особый случай · Если попытка завершилась сбоем\
`OperationCanceledException → TurnOutcome.Canceled или TurnOutcome.Error · Exception → Error` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1651-1665`

**12 · C → F** · Событие · Сначала очистить поток\
`TurnEnded(AgentId) → LiveHub.OnTurnEnded(AgentId)` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1689-1698`

**13 · C → E** · Запись · Затем записать итог\
`AgentState.Idle · LastError · LastErrorAt · PersistHistory · SaveState · NotifySpawnerOfFailure` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1702-1757`

**14 · C → F** · Событие · Освободить сессию\
`_turnCts.TryRemove(id, out _) → session.EndTurn() → SessionsChanged` · `src/Shoggoth.Core/Runtime/AgentSupervisor.cs:1408-1419`

**15 · B → C** · Вызов · Снапшот политики ретраев\
`SnapshotRetryPolicy() → RetryPolicySnapshot · ApplyRetryPolicy под локом` · `src/Shoggoth.Core/Runtime/HostRuntimeOptions.cs:72-96`

## Связанные тесты

- Ограниченный бюджет даёт успех при восстановлении и ошибку при исчерпании. `tests/Shoggoth.Core.Tests/RetryPolicyTests.cs:57-86`
- Клиент не повторяет HTTP-ошибку и не повторяет запрос после первых данных. `tests/Shoggoth.Core.Tests/Wave2RegressionTests.cs:143-179`
- При активном подчинённом живой сигнал финального отчёта пропускается. `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:203-223`

## Методы C# в диапазонах шагов

- 02, 04, 06, 09, 11, 12, 13 · [AgentSupervisor.RunClaimedTurnAsync · 1422-1758](../catalog/methods-2.md#method-24)
- 03 · [RetryingLlmClient.IsRetryable · 77-88](../catalog/methods-6.md#method-124)
- 03 · [RetryingLlmClient.StreamAsync · 30-75](../catalog/methods-6.md#method-125)
- 05 · [AgentSupervisor.CanRetryTurn · 1779-1794](../catalog/methods-1.md#method-16)
- 05 · [AgentSupervisor.IsRetryableTurnError · 1769-1771](../catalog/methods-1.md#method-18)
- 05 · [AgentSupervisor.TurnRetryBackoff · 1800-1806](../catalog/methods-2.md#method-30)
- 07 · [LiveHub.OnSessionsChanged · 188-192](../catalog/methods-5.md#method-84)
- 07 · [LiveHub.OnTurnEnded · 179-186](../catalog/methods-5.md#method-85)
- 08 · [AgentSupervisor.CancelTurn · 2204-2221](../catalog/methods-1.md#method-15)
- 10 · [AgentSupervisor.RouteFinalText · 1921-2006](../catalog/methods-2.md#method-23)
- 14 · [AgentSupervisor.RunTurnAsync · 1386-1420](../catalog/methods-2.md#method-25)
- 15 · [HostRuntimeOptions.ApplyRetryPolicy · 86-96](../catalog/methods-4.md#method-64)
- 15 · [HostRuntimeOptions.SnapshotRetryPolicy · 72-83](../catalog/methods-4.md#method-65)
