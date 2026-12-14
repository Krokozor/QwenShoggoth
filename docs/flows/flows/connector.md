# Как задание проходит через коннектор · `connector`

[Карта](../INDEX.md) · [Схема](../index.html#connector) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/connector.md) · [JSON 1](../graph/connector-1.json) · [JSON 2](../graph/connector-2.json)

Коннектор сам запрашивает работу у шлюза. Шлюз резервирует один физический слот, связывает задание с открытым запросом QwenShoggoth и возвращает ответ по этому соединению.

- **Владелец состояния** — Шлюз хранит исполнителей в workers, планировщик ведёт очередь waiters, коннектор отслеживает текущую генерацию в running.
- **Вход** — Шлюз связывает запрос chat/completions с исполнителем по данным POST /worker/poll о моделях и доступной ёмкости.
- **Выход** — Обработчик result передаёт тело POST /worker/result в исходное соединение job.client как поток SSE или JSON.
- **Правило** — Все модели одного исполнителя делят его единственный w.job и общие места ожидания.
- **Сбой или отмена** — Если X-Job-Id не совпадает с текущим заданием, шлюз отклоняет результат с HTTP 409 и кодом expired_job.

**Рядом**

- [Как шлюз обновляет список моделей](discovery.md)
- [От запроса агента до ответа модели](inference.md)
- [Выбор модели и срок аренды слота](slot-manager.md)

## Участники

- **A** Клиент агента · `OpenAiLlmClient`
- **B** Шлюз · `gateway`
- **C** Пул заданий · `scheduler`
- **D** Коннектор · `connect / generate`
- **E** Адаптер · `chatResponse`
- **F** Движок · `OpenAI/Ollama/Anthropic`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · D → B** · Вызов · Объявить доступные модели\
`POST /worker/poll · {model, context, engine, protocol, models, busy, queue, running, chatParts}` · `@connector.mjs:136-162`

**02 · B → C** · Запись · Обновить состояние исполнителя\
`poll(hash, info, res) · validateInfo(info) · workers.set(id, w) · pool.advance()` · `@server.mjs:124-174`

**03 · A → B** · Вызов · Передать запрос модели\
`POST /p/{modelBase64url}/v1/chat/completions · {model, messages, tools, stream}` · `@server.mjs:353-373`

**04 · B → C** · Вызов · Найти совместимый слот\
`admit(body, client, owner, extended) → {id, client, owner, extended, model, stream, request}` · `@pool.mjs:80-88`

**05 · C → C** · Запись · Если занято, поставить в очередь\
`remainingSeats() · Buffer.from(JSON.stringify(body)) · waiters.push(job)` · `@pool.mjs:89-106`

**06 · C → B** · Запись · Зарезервировать исполнителя\
`advance() → assign(w, job) → dispatch(w)` · `@pool.mjs:52-78`

**07 · B → D** · Ответ · Ответить на открытый опрос\
`dispatch(w) → HTTP 200 {id, request}` · `@server.mjs:108-122`

**08 · D → E** · Вызов · Перепроверить задание\
`generate(base, key, local, job, signal) → chatResponse(local, job.request, signal)` · `@connector.mjs:111-125`

**09 · E → F** · Вызов · Выбрать протокол движка\
`POST /v1/chat/completions | /api/chat | /v1/messages · local.headers · AbortSignal` · `@providers.mjs:187-196`

**10 · F → E** · Ответ · Вернуть ответ через адаптер\
`streamChat(stream, model, ollama) → chat.completion.chunk · usage · [DONE]` · `@providers.mjs:134-184`

**11 · D → B** · Вызов · Отправить результат задания\
`POST /worker/result · X-Job-Id · X-Engine-Status · X-Engine-Field` · `@connector.mjs:123-134`

**12 · B → A** · Ответ · Передать поток и освободить слот\
`result(req, res, w) · pipeline(req, limit, job.client) · pool.advance()` · `@server.mjs:177-203`

**13 · A → C** · Особый случай · При отмене снять задание\
`job.client.once('close', …) · w.job = null` · `@pool.mjs:52-63`

**14 · B → D** · Событие · При несовпадении ID отменить\
`POST /worker/poll {running} → {cancel} · current.abort.abort()` · `@connector.mjs:160-172`

## Связанные тесты

- Очередь FIFO, четвёртый запрос и разделение ответов `@gateway.test.mjs:212-237`
- Отмена до ответа и отклонение позднего результата `@gateway.test.mjs:128-158`
- Поток, вызовы инструментов и разделение ключей `@gateway.test.mjs:330-358`
