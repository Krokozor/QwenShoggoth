# Где проверяется поведение

[Карта](INDEX.md) · [Проверки документации](CHECKS.md) · QwenShoggoth `main` · Shoggoth-Connector `b521594`

Каждая ссылка справа открывает сценарий с пояснением, что проверяется в указанном диапазоне. Один диапазон может включать несколько тестов.

## Вопросы для ревью

- [Сигналы](details/attention.md). Что увидит оператор, если сравнить окончание хода с активным потомком и восстановление из того же журнала? Учитывайте отметку прочтения в браузере.
- [Повторы](details/retry.md). В какой момент должна вступать в силу смена режима? При одинаковой серии сбоев сравните число попыток до и после изменения RetryMode в паузе.

Это вопросы для сквозной проверки. Решение о желаемом поведении остаётся за мейнтейнером.

## Диапазоны исходного кода

Пути начинаются в QwenShoggoth. Символ `@` обозначает Shoggoth-Connector.

- `@gateway.test.mjs:128-158` → [connector](flows/connector.md)
- `@gateway.test.mjs:212-237` → [connector](flows/connector.md)
- `@gateway.test.mjs:330-358` → [connector](flows/connector.md)
- `tests/Shoggoth.Core.Tests/AgentLoopTests.cs:94-120` → [loop](flows/agent-loop.md)
- `tests/Shoggoth.Core.Tests/AgentLoopTests.cs:146-177` → [loop](flows/agent-loop.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:50-78` → [human](flows/human.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:104-125` → [human](flows/human.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:128-145` → [state](flows/state.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:128-142` → [human](flows/human.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:288-309` → [state](flows/state.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorPersistenceTests.cs:311-327` → [turn](flows/agent-turn.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:122-135` → [turn](flows/agent-turn.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:137-171` → [turn](flows/agent-turn.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:173-223` → [attention](flows/attention.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:203-223` → [retry](flows/retry-policy.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:500-519` → [delegation](flows/delegation.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:694-709` → [loop](flows/agent-loop.md)
- `tests/Shoggoth.Core.Tests/AgentSupervisorTests.cs:711-721` → [loop](flows/agent-loop.md)
- `tests/Shoggoth.Core.Tests/AttentionServiceTests.cs:49-90` → [attention](flows/attention.md)
- `tests/Shoggoth.Core.Tests/AuditRegressionTests.cs:239-260` → [inference](flows/inference.md)
- `tests/Shoggoth.Core.Tests/BackgroundJobTests.cs:71-84` → [jobs](flows/jobs.md)
- `tests/Shoggoth.Core.Tests/BackgroundJobTests.cs:181-229` → [jobs](flows/jobs.md)
- `tests/Shoggoth.Core.Tests/BrowserToolsTests.cs:414-429` → [browser](flows/browser.md)
- `tests/Shoggoth.Core.Tests/BrowserToolsTests.cs:475-490` → [browser](flows/browser.md)
- `tests/Shoggoth.Core.Tests/BrowserToolsTests.cs:1321-1353` → [browser](flows/browser.md)
- `tests/Shoggoth.Core.Tests/CoreReviewTests.cs:424-449` → [inference](flows/inference.md)
- `tests/Shoggoth.Core.Tests/CoreReviewTests.cs:538-560` → [jobs](flows/jobs.md)
- `tests/Shoggoth.Core.Tests/FileAgentStoreTests.cs:124-141` → [state](flows/state.md)
- `tests/Shoggoth.Core.Tests/FileAgentStoreTests.cs:246-262` → [attachments](flows/attachments.md)
- `tests/Shoggoth.Core.Tests/GatewayClientTests.cs:57-104` → [inference](flows/inference.md)
- `tests/Shoggoth.Core.Tests/GitWorkspaceTests.cs:55-81` → [git](flows/git.md)
- `tests/Shoggoth.Core.Tests/HotServerSwitchTests.cs:148-174` → [slot](flows/slot-manager.md)
- `tests/Shoggoth.Core.Tests/KanbanServiceTests.cs:64-78` → [board](flows/board.md)
- `tests/Shoggoth.Core.Tests/LlmClientTests.cs:226-263` → [attachments](flows/attachments.md)
- `tests/Shoggoth.Core.Tests/LlmClientTests.cs:265-301` → [attachments](flows/attachments.md)
- `tests/Shoggoth.Core.Tests/ManagementToolsTests.cs:416-434` → [delegation](flows/delegation.md)
- `tests/Shoggoth.Core.Tests/McpClientTests.cs:54-96` → [mcp](flows/mcp.md)
- `tests/Shoggoth.Core.Tests/McpClientTests.cs:345-405` → [mcp](flows/mcp.md)
- `tests/Shoggoth.Core.Tests/McpServerTests.cs:172-204` → [mcp](flows/mcp.md)
- `tests/Shoggoth.Core.Tests/ProfileLoaderTests.cs:62-81` → [project](flows/project.md)
- `tests/Shoggoth.Core.Tests/ProfileLoaderTests.cs:109-126` → [project](flows/project.md)
- `tests/Shoggoth.Core.Tests/ProjectRegistryTests.cs:143-160` → [project](flows/project.md)
- `tests/Shoggoth.Core.Tests/ProjectRegistryTests.cs:227-245` → [project](flows/project.md)
- `tests/Shoggoth.Core.Tests/ProtocolToolsTests.cs:70-93` → [delegation](flows/delegation.md)
- `tests/Shoggoth.Core.Tests/QueueStatusTests.cs:23-54` → [queue](flows/slot-queue.md)
- `tests/Shoggoth.Core.Tests/QueueStatusTests.cs:70-114` → [queue](flows/slot-queue.md)
- `tests/Shoggoth.Core.Tests/QueueStatusTests.cs:184-211` → [queue](flows/slot-queue.md)
- `tests/Shoggoth.Core.Tests/RetryPolicyTests.cs:57-86` → [retry](flows/retry-policy.md)
- `tests/Shoggoth.Core.Tests/ReviewServiceTests.cs:168-209` → [git](flows/git.md)
- `tests/Shoggoth.Core.Tests/ReviewServiceTests.cs:431-454` → [git](flows/git.md)
- `tests/Shoggoth.Core.Tests/SelfBuildTests.cs:228-255` → [build](flows/build.md)
- `tests/Shoggoth.Core.Tests/SelfBuildTests.cs:297-352` → [build](flows/build.md)
- `tests/Shoggoth.Core.Tests/SelfBuildTests.cs:516-582` → [build](flows/build.md)
- `tests/Shoggoth.Core.Tests/SlotLifetimeTests.cs:59-79` → [slot](flows/slot-manager.md)
- `tests/Shoggoth.Core.Tests/SlotPrioritizationTests.cs:88-111` → [slot](flows/slot-manager.md)
- `tests/Shoggoth.Core.Tests/TaskDependenciesTests.cs:12-46` → [board](flows/board.md)
- `tests/Shoggoth.Core.Tests/Wave2RegressionTests.cs:143-179` → [retry](flows/retry-policy.md)
- `tests/Shoggoth.Core.Tests/Wave2RegressionTests.cs:273-293` → [loop](flows/agent-loop.md)
- `tests/Shoggoth.Core.Tests/Wave2RegressionTests.cs:298-321` → [board](flows/board.md)
- `tests/Shoggoth.Host.Tests/AttentionCaseTests.cs:42-56` → [attention](flows/attention.md)
- `tests/Shoggoth.Host.Tests/GatewayDiscoveryTests.cs:97-111` → [discovery](flows/discovery.md)
- `tests/Shoggoth.Host.Tests/GatewayDiscoveryTests.cs:165-193` → [discovery](flows/discovery.md)
- `tests/Shoggoth.Host.Tests/GatewayDiscoveryTests.cs:231-247` → [discovery](flows/discovery.md)
- `tests/Shoggoth.Host.Tests/LiveHubTests.cs:120-137` → [live](flows/live.md)
- `tests/Shoggoth.Host.Tests/LiveHubTests.cs:152-182` → [live](flows/live.md)
