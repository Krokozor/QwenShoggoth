# AGENT TODO — индивидуальный TODO-план агента (opencode-механика + QP-управление)

> Статус: **реализовано** (2026-12-10). Решения владельца: v1 — механика opencode
> (одна тулза, план живёт в истории, НИКАКИХ реинжекций); UI — панель QP-стиля
> (двусторонняя правка); периодические напоминания — v2 и только от роли user
> с пометкой «автоматическое сообщение», периодичность в настройках.
> Канбан и TODO — разные уровни планирования (канбан = общие задачи группы,
> TODO = очерёдность действий одного агента); старый вердикт «дубль»
> (tools-inventory §4, steal-list §213) снят.
>
> Проверка: build 0 errors / 0 warnings; тесты 595 (Core 527 + Host 68):
> +22 новых (TodoServiceTests 13 + TodoWriteToolTests 9) и +1 LiveHubTests
> (todo relay). Живой smoke (временный data-каталог): GET todo → 404 «плана
> нет» → POST → GET 3 пункта со статусами → невалидный статус → 400;
> /agents и /agents/{id}/chat — 200, кнопка TODO на месте.
> Документация: DESIGN.md §8.2 (todo.json), §19 (TODO-система),
> tools-inventory.md §4 (вердикт обновлён).

## Проблема / основание

В QP TODO-система держится на state-блоке (`todo=` строки в начале каждого
хода). У нас `v1/chat/completions` и state-блока нет — старый вердикт
(tools-inventory §4): «per-agent TODO имеет смысл вместе со state-блоком —
потом». Изучен opencode (`packages/core/src/tool/plugin/todo.ts`,
`todowrite.txt`, `session/composer/todos.ts`):

- одна тулза `todowrite`: **весь список** каждый вызов, замещает предыдущий;
  статусы pending/in_progress/completed/cancelled;
- **серверного состояния нет**: текущий список — input последнего завершённого
  вызова в истории сообщений (UI выводит его сканированием);
- результат тулза — компактная сводка; модель видит план только через историю
  (свой последний вызов + сводку). Реинжекций в промпт-конвейере НЕТ
  (проверено: prompt.ts / system.txt / to-llm-message.ts — упоминаний нет).

Ограничения нашего стека, зафиксированные в обсуждении (2026-12-10):

1. **KV-кеш**: инжекция в system-сообщение ломает префикс (пересчёт всего
   промпта при каждом изменении плана). История append-only — кеш живёт.
2. **Галлюцинации**: синтетические tool-пары в истории → модель имитирует
   вызовы; зарекламентированный `todo_read` → рандомные вызовы и зацикливание.
   Отсюда: v1 без реинжекций вообще, `todo_read` не делаем.
3. **Граница хода**: «нет tool_calls → report_done» (§4.3) — mid-turn
   инжекции опасны преждевременным закрытием хода. v2-напоминания — только
   на границе хода (в `RunTurnAsync` рядом со слиянием inbox).

## Решения

| Вопрос | Решение |
|---|---|
| Хранилище | `data/agents/<id>/todo.json` — папка агента = его дом (модель владения QP); атомарно, битый файл → карантин (JsonFileStore) |
| Пустой список | удаляет файл («нет файла — нет списка», правило QP) |
| Источник правки | `LastModifiedBy`: `agent` (тулза) / `user` (UI/API) — штамп QP |
| Тулза | одна `todo_write`: весь список, статусы pending/in_progress/completed |
| Результат тулза | нумерованный список QP-формата (`TODO (N/M done):` + `1. [x] …`) + all-done nag — якорь актуального состояния для мелких моделей |
| Видимость модели | история: свой последний вызов + результат-список (opencode) |
| Видимость человека | панель QP-стиля над чатом (двусторонняя правка) + бейдж на карточке /agents |
| Realtime | `TodoService.Changed` → LiveHub → перерисовка (паттерн KanbanService.Changed) |
| v2 (бэклог) | напоминания от роли user на границе хода: `From="runtime"` + префикс «[Автоматическое сообщение системы…]», интервал в настройках, логика QP TodoReminder (хэш изменения + периодичность + «edited by user» + капы 15×120) |

## Волна 1 — ядро (Core + Infrastructure + проводка)

- **`Core/Todo/TodoList.cs`** — домен: `TodoStatus { Pending, InProgress,
  Completed }` (snake_case через существующий JsonStringEnumConverter),
  `TodoItem { Content, Status }`, `TodoList { Version=1, Items,
  LastModifiedBy, UpdatedAt }`.
- **`IAgentStore`**: `LoadTodo(agentId)` / `SaveTodo(agentId, list)`.
  `FileAgentStore`: путь `agents/<id>/todo.json`; пустой список → `File.Delete`
  (если есть); чтение — `JsonFileStore.Read` (карантин битого встроен).
  Единственная реализация интерфейса — фейков нет, расширение безопасно.
- **`Core/Todo/TodoService.cs`** — единственная точка мутаций:
  - `Get(agentId)` — список (null — файла нет);
  - `Write(agentId, items, source)` — штамп источника/времени, фильтр пустых
    текстов, сохранение, домен-событие `todo.updated` {agent, source, done,
    total}, `Changed(agentId)`;
  - операции UI (все source=`user`): `Add`, `Remove(index)`,
    `SetStatus(index, status)`, `EditText(index, text)` (пустой текст →
    удаление пункта при записи), `Clear`;
  - актор события: `user` → «human», агент → «agent:{id}».
- **`Core/Tools/Todo/TodoWriteTool.cs`** — `ITool` по образцу ReadFileTool:
  - схема: `todos: [{content: string, status?: enum}]`;
  - валидация: нет `todos` → ошибка; неизвестный статус → ошибка со списком
    допустимых; пустой/whitespace content → пропуск пункта; нет статуса →
    pending;
  - `todos: []` → очистка (удаление файла), результат «список очищен»;
  - результат — `RenderList`: `TODO (N/M done):` + `1. [x]/[>]/[ ] текст` +
    при 100% nag («отчитайся и очисти список»);
  - описание тулзы — контракт opencode: проактивно при ≥3 шагах, весь список
    каждый вызов, in_progress при старте / completed по факту, только при
    изменении.
- **Program.cs**: `AddSingleton<TodoService>`; регистрация тулзы в реестр
  (паттерн одиночной регистрации RebuildTool). Профили не трогаем:
  `allowedTools: []` у director/worker = всё разрешено, denied-списки
  менеджмент-тулз todo_write не содержат.

## Волна 2 — UI (Host)

- **LiveHub**: подписка на `TodoService.Changed` → `RaiseChanged` (как
  `_kanban.Changed`); конструктор получает TodoService.
- **AgentChat.razor**: кнопка «TODO» с бейджем «N/M» в тулбаре (паттерн
  QP ChatView.xaml:237) + панель между тулбаром и chat-log (QP: панель НАД
  чатом): заголовок + счётчик + «очистить» + «×» (свернуть); строки пункта —
  чекбокс (completed/pending), «▶» (in_progress), «×» (удалить), inline-правка
  текста (@onchange = LostFocus-сейв QP), номер 1-based; низ — поле ввода +
  «+» (Enter — добавить). Все правки → TodoService (source=user).
  Состояние панели — в @code (open/close), перерисовка через Hub.Changed.
- **Agents.razor**: бейдж на карточке: «todo N/M» + текущий in_progress
  пункт (truncate 40) — pill-идея opencode для монитора мультиагентки.
- **Api.cs**: `GET /api/agents/{id}/todo` (список), `POST /api/agents/{id}/todo`
  (весь список, source=human).
- **CSS**: стили панели в существующий stylesheet (тёмная тема, палитра
  бейджей как у QP: done — приглушённый, in_progress — акцент).

## Волна 3 — тесты

- `TodoServiceTests` (Core): запись/чтение roundtrip; пустой список → файл
  удалён; битый файл → null (карантин); штамп источника agent/user;
  Add/Remove/SetStatus/EditText/Clear (границы индексов, пустой текст →
  удаление); Changed-событие; домен-событие `todo.updated`.
- `TodoWriteToolTests` (Core): валидный вызов → файл + результат-список;
  `[]` → очистка; неизвестный статус → ошибка; пустые content → пропуск;
  all-done nag; формат маркеров [x]/[>]/[ ].
- `FileAgentStoreTests`: доп. кейсы todo roundtrip (если конвенция позволяет).
- Host: конвенция — без новых UI-тестов; живой smoke (панель в чате, бейдж
  на /agents, GET/POST todo через API).

## Осознанно НЕ делаем (бэклог)

- `todo_read` тулза и синтетические tool-пары в истории — галлюцинации
  (имитация вызовов, рандомные вызовы, зацикливание) — решение владельца.
- System-аддендум плана — инвалидирует KV-префикс — решение владельца.
- `agent_todo` для директора (видимость планов воркеров) — та же логика
  Surface-тулз; когда понадобится — read-only, только профиль директора.
- Пробуждение агента inbox-сообщением при правке плана человеком — смысла
  нет: правка доедет на ближайшем ходе (решение владельца 2026-12-10).
- v2-напоминания (user-роль, граница хода, интервал в настройках) — отдельной
  волной после плейтеста v1.

## Документация после реализации

- DESIGN.md §8.2: `todo.json` в структуре `data/agents/<id>/`.
- DESIGN.md §18 (или новый §): TODO-система — тулза, сервис, панель, v2-план.
- tools-inventory.md §4: вердикт по TODO обновить (реализовано, v1).
- Этот документ: статус → «реализовано» с фактами (тесты, smoke).