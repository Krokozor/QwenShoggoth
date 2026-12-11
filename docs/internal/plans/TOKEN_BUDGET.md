# TOKEN BUDGET — серверный счётчик токенов + бюджет-гвард компакции

> Статус: **реализовано** (2026-12-11). QP-паттерн (ContextMaintenance.
> EnsureBudgetAsync; DESIGN.md §16.5 «граница по серверным счётчикам»).
> Проверка: build 0 errors; Core 709/709, Host 115/115 зелёные.

## Проблема

Порог авто-компакции — фиксированная константа `MaxEstimatedTokens`
(по умолчанию 24000) при оценке chars/4. Два изъяна:

1. chars/4 занижает кириллицу (и не-ASCII вообще) — компакция триггерилась
   «не вовремя»; страховкой был overflow-retry (400 → принудительная
   компакция), но ход при этом тратился.
2. Фиксированный порог игнорирует окно сервера: на контексте в 1M токенов
   компакция срабатывала на 24k (рано), на узком окне — поздно.

## Решение

**Бюджет-гвард** (`AgentCompactionCoordinator.NeedsCompactionAsync`):
компакция, когда свободного контекста не хватает на генерацию (MaxTokens
профиля) плюс резерв на служебные вызовы (суммаризация/слияние слоёв):

    free = ContextLimit − promptSize
    compact when free < MaxTokens + ReserveTokens   (ReserveTokens = 1000)

- Окно — `ServerEndpoint.ContextLimit` (servers.json; реальный n_ctx сервера
  в OpenAI-совместимом API не отдаётся, конфиг владельца честнее фиксированной
  константы).
- Размер промпта — серверный счётчик `POST /tokenize` (ITokenCounter): точное
  число токенов текста, который реально уходит в запрос (content + tool_calls;
  Reasoning не входит — BuildMessage его не отправляет). Фолбэк — chars/4
  (EstimateTokens): нет счётчика / 404 / сеть легла.
- Окно неизвестно (ContextLimit=0) или endpoint не разрешён — прежний
  фиксированный порог MaxEstimatedTokens.

**ITokenCounter** (`Core/Llm/ITokenCounter.cs`) — опциональная возможность
клиента (`CountTokensAsync(text) → int?`):

- `OpenAiLlmClient` — POST /tokenize (llama.cpp → `{"tokens":[...]}`,
  vLLM → `{"tokens":[...], "count":...}`). Эндпоинт живёт в КОРНЕ сервера,
  не под /v1-алиасом: llama.cpp на /v1/tokenize отвечает 404 (проверено на
  живом сервере) — клиент срезает /v1-суффикс из BaseAddress. Null при
  404/405/501, сетевом сбое, unexpected-формате — гвард деградирует в
  chars/4. Отмена наружу не глотается (кроме таймаута HttpClient).
- `RetryingLlmClient`, `SlotLeaseLlmClient` — прозрачно делегируют
  внутреннему клиенту (если умеет).
- `ScriptedLlmClient` — `TokenCount` (null = «сервер без счётчика») +
  `CountedTexts` для ассертов.

**Резолв** `AgentSupervisor.ResolveLlm` возвращает весь `ServerEndpoint`
(гварду нужны ContextLimit + клиент), а не разложенный кортеж.

## Связанные фиксы той же сессии

- **Компакция на слоте хода**: на MaxParallel=1 отдельный клиент компакции
  вставал в очередь за слотом хода, который освобождался только после её
  завершения (дедлок до SlotWaitTimeout, тихо в Failed). MaybeCompactAsync/
  ForceCompactAsync получают клиент хода; ручная компакция переиспользует
  тёплую аренду. Детали — CHAT_SLOTS.md «Фикс (2026-12-11)».
- **EstimateTokens больше не считает Reasoning** — BuildMessage его не
  отправляет; учёт завышал оценку (компакция триггерилась раньше срока).

## Тесты

- `Compaction_BudgetGuard_FitsWindow_NoCompaction` — маленький разговор без
  счётчика: свободно >> MaxTokens+Reserve → компакции нет.
- `Compaction_BudgetGuard_ExactCountOverflows_Compacts` — chars/4 сказал бы
  «влезает», счётчик даёт 900 (окно 1000): 100 < 100+50 → компакция. Доказывает,
  что гвард использует /tokenize, а не chars/4.
- `Compaction_BudgetGuard_ExactCountFits_DespiteBigChars_NoCompaction` —
  chars/4 сказал бы «не влезает» (100k символов), счётчик 5000 → ложной
  компакции нет.
- `CountTokens_ReturnsServerArrayLength` — `{"tokens":[...]}` → длина; путь
  `/tokenize` в корне (не `/v1/tokenize` — регресс на 404 llama.cpp).
- `CountTokens_NotFound_ReturnsNull`, `CountTokens_UnexpectedFormat_ReturnsNull`
  — деградация без падения.
- `Compaction_MaxParallelOne_UsesTurnSlot_NoDeadlock` — регресс дедлока слота.
- `EstimateTokens_IgnoresReasoning_NotSentToServer`.