# Как шлюз обновляет список моделей · `discovery`

[Карта](../INDEX.md) · [Схема](../index.html#discovery) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

[Пояснения и условия](../details/discovery.md) · [JSON 1](../graph/discovery-1.json) · [JSON 2](../graph/discovery-2.json)

QwenShoggoth получает снимок слотов и решает, сколько запросов можно начать или поставить в очередь. Подробные сведения о серверах загружаются отдельно по кнопке.

- **Владелец состояния** — GatewayDiscovery хранит источник, GatewayStatus и счётчик сбоев, SlotManager ведёт список доступных серверов.
- **Вход** — FetchAsync получает от GET /v1/capacity список models и необязательные сведения slots для выбранного Source.
- **Выход** — Из GatewayModel формируются ServerEndpoint и число свободных мест для SlotManager.SyncGateway.
- **Правило** — При обновлении шлюза PriorityGate берёт минимум из общей ёмкости и суммы локально занятых и свободных мест.
- **Сбой или отмена** — При HTTP 401 или 403 либо после трёх последовательных сбоев опроса RefreshAsync снимает модели шлюза с маршрутизации.

**Рядом**

- [Как задание проходит через коннектор](connector.md)
- [Выбор модели и срок аренды слота](slot-manager.md)
- [От запроса агента до ответа модели](inference.md)

## Участники

- **A** Настройки · `GatewayPanel`
- **B** Обнаружение · `GatewayDiscovery`
- **C** Конфигурация · `gateway.json`
- **D** Шлюз · `gateway`
- **E** Слоты · `SlotManager`
- **F** Виджет слотов · `SystemDock`

## Переходы

Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.

**01 · C → B** · Ответ · При старте прочитать настройки\
`Source(Url, ApiKey, Route) → ServerRoute` · `src/Shoggoth.Host/GatewayDiscovery.cs:49-62`

**02 · A → B** · Вызов · Подключить или сменить шлюз\
`ConfigureAsync(string url, string key, CancellationToken ct)` · `src/Shoggoth.Host/Components/GatewayPanel.razor:113-121`

**03 · B → B** · Вызов · Проверить адрес и ключ\
`Validate(url, key) → Source · SecretRedactor.Register(key)` · `src/Shoggoth.Host/GatewayDiscovery.cs:65-76`

**04 · B → D** · Вызов · Запросить ёмкость\
`GET /v1/capacity · Authorization Bearer → {models[], slots[]}` · `src/Shoggoth.Host/GatewayDiscovery.cs:189-199`

**05 · D → B** · Ответ · Вернуть модели и слоты\
`pool.snapshot(selected) → {models, slots} · members.deviceOwners()` · `@server.mjs:325-341`

**06 · B → B** · Вызов · Проверить весь снимок\
`FetchAsync(Source, CancellationToken) → List<GatewayModel>` · `src/Shoggoth.Host/GatewayDiscovery.cs:196-217`

**07 · B → C** · Запись · Сохранить проверенный источник\
`ConfigureAsync(url, key, ct) или SwitchAsync(ServerRoute) → AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(source))` · `src/Shoggoth.Host/GatewayDiscovery.cs:78-113`

**08 · B → E** · Вызов · Сформировать адреса моделей\
`SyncGateway(IReadOnlyList<(ServerEndpoint Endpoint, int Free)> snapshot)` · `src/Shoggoth.Host/GatewayDiscovery.cs:260-282`

**09 · E → E** · Запись · Обновить маршруты\
`SyncGateway(snapshot) · RejectWaiters()` · `src/Shoggoth.Core/Slots/SlotManager.Gateway.cs:68-120`

**10 · E → E** · Запись · Пересчитать доступную ёмкость\
`PriorityGate.UpdateRemoteCapacity(total, free) · min(total, active + free)` · `src/Shoggoth.Core/Slots/PriorityGate.cs:41-53`

**11 · B → A** · Событие · Показать модели и очередь\
`Gateway.Status.Models → GatewayModel · GatewayProvider.Caption` · `src/Shoggoth.Host/Components/GatewayPanel.razor:25-42`

**12 · E → F** · Ответ · Показать местные аренды\
`RoutedEndpoints + GetGate(id) + GetState(id) + Usage.List() → List<SlotView>` · `src/Shoggoth.Host/Components/SystemDock.razor:135-154`

**13 · B → D** · Вызов · По кнопке запросить сведения\
`GetServersAsync(ct) · GET /v1/servers → string` · `src/Shoggoth.Host/GatewayDiscovery.cs:168-187`

**14 · B → E** · Особый случай · При отказе скрыть модели\
`RefreshAsync(ct) · SyncGateway([]) · Changed` · `src/Shoggoth.Host/GatewayDiscovery.cs:131-159`

## Связанные тесты

- Горячая смена лимитов и моделей без записи в servers.json `tests/Shoggoth.Host.Tests/GatewayDiscoveryTests.cs:165-193`
- Потеря связи, восстановление и отзыв доступа `tests/Shoggoth.Host.Tests/GatewayDiscoveryTests.cs:231-247`
- Изолированный запрос подробностей и прямой режим `tests/Shoggoth.Host.Tests/GatewayDiscoveryTests.cs:97-111`

## Методы C# в диапазонах шагов

- 03 · [GatewayDiscovery.Validate · 65-76](../catalog/methods-3.md#method-58)
- 04, 06 · [GatewayDiscovery.FetchAsync · 189-218](../catalog/methods-3.md#method-54)
- 07 · [GatewayDiscovery.ConfigureAsync · 78-93](../catalog/methods-3.md#method-52)
- 07 · [GatewayDiscovery.SwitchAsync · 95-114](../catalog/methods-3.md#method-57)
- 08 · [GatewayDiscovery.Apply · 260-282](../catalog/methods-3.md#method-51)
- 09 · [SlotManager.SyncGateway · 69-121](../catalog/methods-7.md#method-139)
- 10 · [PriorityGate.UpdateRemoteCapacity · 43-53](../catalog/methods-6.md#method-113)
- 13 · [GatewayDiscovery.GetServersAsync · 169-187](../catalog/methods-3.md#method-55)
- 14 · [GatewayDiscovery.ExecuteAsync · 131-136](../catalog/methods-3.md#method-53)
- 14 · [GatewayDiscovery.RefreshAsync · 138-159](../catalog/methods-3.md#method-56)
