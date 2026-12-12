using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Git;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Review;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Git;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Git;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;
using TaskStatus = Shoggoth.Core.Board.TaskStatus;

namespace Shoggoth.Harness;

/// <summary>
/// Сценарии харнесса (DESIGN.md §16.18). Ассерт по внешнему эффекту
/// (файл создан/прочитан, чанки сошлись), а не по поведению модели.
/// </summary>
public static class Scenarios
{
    /// <summary>Round-trip хранилища: TaskCard + DomainEvent через JsonFileStore.</summary>
    public static async Task<int> StorageRoundtrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_harness_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JsonFileStore(root);
            var board = new JsonTaskBoard(store);
            var log = new FileEventLog(store);

            var agentId = AgentId.New();
            var card = new TaskCard
            {
                Id = "T-1",
                Title = "Smoke",
                Description = "storage-roundtrip",
                Status = TaskStatus.Backlog,
                Assignee = agentId,
                CreatedBy = "harness",
            };
            board.Save(card);
            log.Append(new DomainEvent
            {
                Type = "task.created",
                PayloadJson = JsonSerializer.Serialize(card, JsonFileStore.Options),
                Actor = "harness",
            });

            var failures = new List<string>();

            var loaded = board.Load();
            if (loaded.Count != 1)
            {
                failures.Add($"ожидал 1 карточку, получил {loaded.Count}");
            }
            else
            {
                if (loaded[0].Id != "T-1") failures.Add($"id: ожидал T-1, получил {loaded[0].Id}");
                if (loaded[0].Assignee != agentId) failures.Add("assignee (AgentId) не выжил round-trip");
                if (loaded[0].Status != TaskStatus.Backlog) failures.Add("status не выжил round-trip");
            }

            var events = log.Read();
            if (events.Count != 1)
            {
                failures.Add($"ожидал 1 событие, получил {events.Count}");
            }
            else if (events[0].Seq != 1 || events[0].Type != "task.created")
            {
                failures.Add($"событие: seq/type разошлись ({events[0].Seq}/{events[0].Type})");
            }

            // Обновление: второй Save с тем же id заменяет карточку, не дублирует.
            card.Status = TaskStatus.InProgress;
            board.Save(card);
            var afterUpdate = board.Load();
            if (afterUpdate.Count != 1 || afterUpdate[0].Status != TaskStatus.InProgress)
            {
                failures.Add("обновление не сработало (дубликат или status не применился)");
            }

            // Счётчик событий продолжает нумерацию после перечитывания журнала.
            log.Append(new DomainEvent { Type = "task.status_changed", Actor = "harness" });
            var eventsAfter = log.Read();
            if (eventsAfter.Count != 2 || eventsAfter[^1].Seq != 2)
            {
                failures.Add($"продолжение нумерации seq: ожидал 2, получил {eventsAfter[^1].Seq}");
            }

            return Report("storage-roundtrip", failures);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL storage-roundtrip: исключение {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch { /* уборка фикстуры — не критична */ }
        }
    }

    /// <summary>Скриптованный LLM: чанки и tool-вызовы выходят как задумано.</summary>
    public static async Task<int> ScriptedLlm()
    {
        try
        {
            var client = new ScriptedLlmClient();
            client.EnqueueText("Hello, ");
            client.EnqueueToolCall("read_file", "{\"path\":\"a.txt\"}");

            var failures = new List<string>();

            var first = await CollectAsync(client);
            if (first.Count != 2 || first[0].Text != "Hello, " || first[^1].Kind != LlmChunkKind.Final)
            {
                failures.Add("текстовый ответ: чанки или Final разошлись");
            }

            var second = await CollectAsync(client);
            if (second.Count == 0
                || second[0].Kind != LlmChunkKind.ToolCallStart
                || second[0].ToolCallName != "read_file")
            {
                failures.Add("tool-вызов: ToolCallStart разошёлся");
            }
            else
            {
                var arguments = string.Concat(second
                    .Where(c => c.Kind == LlmChunkKind.ToolCallArguments)
                    .Select(c => c.ArgumentsDelta));
                if (arguments != "{\"path\":\"a.txt\"}")
                {
                    failures.Add($"tool-вызов: аргументы не склеились из кусков ({arguments})");
                }
            }

            if (client.Requests.Count != 2)
            {
                failures.Add($"запросы: ожидал 2, получил {client.Requests.Count}");
            }

            return Report("scripted-llm", failures);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL scripted-llm: исключение {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Ход агента end-to-end: задача на канбане → вызов тулзы → чистовой текст
    /// (отчёт) → LastReport сохранён. Авто-перехода в Review больше нет
    /// (DIRECTOR_PROTOCOL, волна 1) — карточку двигает директор вручную.
    /// </summary>
    public static async Task<int> AgentTurn()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_harness_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JsonFileStore(root);
            var events = new FileEventLog(store);
            var kanban = new KanbanService(new JsonTaskBoard(store), events);

            var tools = new InMemoryToolRegistry();
            tools.Register(new ReadFileStub());

            var llm = new ScriptedLlmClient();
            llm.EnqueueToolCall("read_file", "{\"path\":\"notes.txt\"}");
            llm.EnqueueText("Прочитал notes.txt, всё хорошо");

            var slots = new SlotManager(
                [new ServerEndpoint { Id = "local", BaseUrl = "http://local/v1" }],
                _ => llm);

            var supervisor = new AgentSupervisor(tools, events, kanban, slots);
            supervisor.RegisterProfile(new AgentProfile
            {
                Id = "worker",
                Name = "Worker",
                SystemPrompt = "Ты — исполнитель. Прочитай файл и отчитайся.",
                AllowedTools = ["read_file"],
            });

            var card = kanban.Create("Прочитать notes.txt", actor: "harness");
            var workerId = supervisor.Spawn("worker", "Worker-1", taskId: card.Id);
            var outcome = await supervisor.RunTurnAsync(workerId);

            var failures = new List<string>();
            if (outcome.Error is not null)
            {
                failures.Add($"ошибка хода: {outcome.Error}");
            }

            // Чистовой текст = отчёт начальству (DIRECTOR_PROTOCOL, волна 1):
            // LastReport сохранён. Спавнера нет — текст остаётся в чате, пуша нет.
            if (supervisor.GetSession(workerId).LastReport != "Прочитал notes.txt, всё хорошо")
            {
                failures.Add("отчёт: не сохранён в сессии");
            }

            // Авто-перехода в Review больше нет (вариант А): карточку двигает
            // директор вручную, ход воркера её не трогает.
            if (kanban.Find(card.Id)!.Status == TaskStatus.Review)
            {
                failures.Add("канбан: карточка сама ушла в Review (авто-переход не удалён)");
            }

            return Report("agent-turn", failures);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL agent-turn: исключение {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch { /* уборка фикстуры — не критична */ }
        }
    }

    /// <summary>
    /// Персистентность и восстановление: ход → «рестарт» → RestoreSessions →
    /// сессия, отчёт и разговор целы (§8.3).
    /// </summary>
    public static async Task<int> Persistence()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_harness_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JsonFileStore(root);
            var events = new FileEventLog(store);
            var kanban = new KanbanService(new JsonTaskBoard(store), events);
            var agentStore = new FileAgentStore(store);
            var tools = new InMemoryToolRegistry();
            var llm = new ScriptedLlmClient();
            llm.EnqueueText("Отчёт сохранён");
            var slots = new SlotManager(
                [new ServerEndpoint { Id = "local", BaseUrl = "http://local/v1" }],
                _ => llm);

            var supervisor = CreateSupervisor(tools, events, kanban, slots, agentStore);
            var card = kanban.Create("Проверка персистентности", actor: "harness");
            var workerId = supervisor.Spawn("worker", "Worker-1", taskId: card.Id);
            await supervisor.RunTurnAsync(workerId);

            var failures = new List<string>();
            // Авто-перехода в Review нет (DIRECTOR_PROTOCOL, волна 1) — карточку
            // двигает директор вручную; ход воркера её не трогает.

            // «рестарт»: новый супервайзер на том же сторе
            var restarted = CreateSupervisor(tools, events, kanban, slots, agentStore);
            var restored = restarted.RestoreSessions();

            if (restored != 1)
            {
                failures.Add($"восстановление: ожидал 1 сессию, получил {restored}");
            }

            var session = restarted.Sessions.FirstOrDefault(s => s.Agent.Id == workerId);
            if (session is null)
            {
                failures.Add("восстановление: сессия не найдена");
            }
            else
            {
                if (session.LastReport != "Отчёт сохранён")
                {
                    failures.Add($"восстановление: отчёт потерялся ({session.LastReport ?? "(null)"})");
                }

                if (session.Conversation.Count < 2)
                {
                    failures.Add($"восстановление: разговор пуст ({session.Conversation.Count})");
                }

                if (session.Agent.CurrentTaskId != card.Id)
                {
                    failures.Add("восстановление: задача потерялась");
                }
            }

            return Report("persistence", failures);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL persistence: исключение {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch { /* уборка фикстуры — не критична */ }
        }
    }

    /// <summary>
    /// Git flow e2e: assign → worktree → агент коммитит → чистовой текст (отчёт) →
    /// директор двигает в Review → аппрувит → мердж в base → Done.
    /// </summary>
    public static async Task<int> GitReviewFlow()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_harness_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // репозиторий
            var repoPath = Path.Combine(root, "repo");
            Directory.CreateDirectory(repoPath);
            var git = new GitService();
            await git.RunAsync(repoPath, ["init", "-b", "main"]);
            await git.RunAsync(repoPath, ["config", "user.email", "harness@shoggoth"]);
            await git.RunAsync(repoPath, ["config", "user.name", "Harness"]);
            File.WriteAllText(Path.Combine(repoPath, "README.md"), "# harness repo");
            await git.RunAsync(repoPath, ["add", "."]);
            await git.RunAsync(repoPath, ["commit", "-m", "init"]);

            var workspace = new GitWorkspace(
                git, [new RepoConfig { Name = "main", Path = repoPath }],
                Path.Combine(root, "workspaces"));

            var store = new JsonFileStore(Path.Combine(root, "data"));
            var events = new FileEventLog(store);
            var kanban = new KanbanService(new JsonTaskBoard(store), events);
            var tools = new InMemoryToolRegistry();
            var llm = new ScriptedLlmClient();
            var slots = new SlotManager(
                [new ServerEndpoint { Id = "local", BaseUrl = "http://local/v1" }],
                _ => llm);
            var supervisor = new AgentSupervisor(
                tools, events, kanban, slots, new FileAgentStore(store),
                gitWorkspace: workspace);
            var review = new ReviewService(kanban, workspace, git, supervisor, events);

            supervisor.RegisterProfile(new AgentProfile
            {
                Id = "worker",
                Name = "Worker",
                SystemPrompt = "Ты — исполнитель.",
            });
            supervisor.RegisterProfile(new AgentProfile
            {
                Id = "director",
                Name = "Director",
                SystemPrompt = "Ты — директор.",
            });

            ManagementTools.RegisterAll(
                tools, kanban, supervisor, new PinnedFilesService(), new TaskHistoryService(events));
            GitTools.RegisterAll(tools, git, workspace, kanban, supervisor);
            ReviewTools.RegisterAll(tools, review);

            var failures = new List<string>();

            // воркер + задача
            var card = kanban.Create("Реализовать фичу", actor: "harness");
            var workerId = supervisor.Spawn("worker", "Worker-1", taskId: card.Id);
            await supervisor.AssignTask(workerId, card.Id);

            var worktree = supervisor.GetSession(workerId).WorkDir;
            if (worktree is null)
            {
                failures.Add("worktree не создан");
                return Report("git-review-flow", failures);
            }

            // «работа агента»: файл в worktree
            File.WriteAllText(Path.Combine(worktree, "feature.txt"), "feature code");

            // ход воркера: git_status → git_commit → чистовой текст (отчёт)
            llm.EnqueueToolCall("git_status", "{}");
            llm.EnqueueToolCall("git_commit", "{\"message\":\"feature\"}");
            llm.EnqueueText("feature закоммичен");
            var workerOutcome = await supervisor.RunTurnAsync(workerId);
            if (workerOutcome.Error is not null)
            {
                failures.Add($"ход воркера: {workerOutcome.Error}");
            }

            // Авто-перехода в Review нет (волна 1, вариант А): карточку директор
            // двигает вручную своим ходом (move_task → review_task).

            // ход директора: move_task(review) → review_task approve → текстовый финал
            // (авто-перехода в Review нет — директор двигает карточку вручную, вариант А)
            var directorId = supervisor.Spawn("director", "Director");
            llm.EnqueueToolCall("move_task",
                $"{{\"task_id\":\"{card.Id}\",\"status\":\"review\"}}");
            llm.EnqueueToolCall("review_task",
                $"{{\"task_id\":\"{card.Id}\",\"verdict\":\"approve\"}}");
            llm.EnqueueText("Ревью завершено");
            var directorOutcome = await supervisor.RunTurnAsync(directorId);
            if (directorOutcome.Error is not null)
            {
                failures.Add($"ход директора: {directorOutcome.Error}");
            }

            // ассерты
            if (kanban.Find(card.Id)!.Status != TaskStatus.Done)
            {
                failures.Add($"канбан: задача не дошла до Done ({kanban.Find(card.Id)!.Status})");
            }

            if (!File.Exists(Path.Combine(repoPath, "feature.txt")))
            {
                failures.Add("git: файл не доехал до base");
            }

            return Report("git-review-flow", failures);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL git-review-flow: исключение {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch { /* уборка фикстуры — не критична */ }
        }
    }

    private static AgentSupervisor CreateSupervisor(
        InMemoryToolRegistry tools,
        FileEventLog events,
        KanbanService kanban,
        SlotManager slots,
        FileAgentStore agentStore)
    {
        var supervisor = new AgentSupervisor(tools, events, kanban, slots, agentStore);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return supervisor;
    }

    public static int Usage(string? scenario)
    {
        Console.Error.WriteLine(scenario is null
            ? "Сценарий не указан."
            : $"Неизвестный сценарий: {scenario}.");
        Console.Error.WriteLine("Доступные: storage-roundtrip, scripted-llm, agent-turn, persistence, git-review-flow");
        return 2;
    }

    private static async Task<List<LlmChunk>> CollectAsync(ILlmClient client)
    {
        var result = new List<LlmChunk>();
        await foreach (var chunk in client.StreamAsync(new LlmRequest { Messages = [] }))
        {
            result.Add(chunk);
        }

        return result;
    }

    private static int Report(string scenario, List<string> failures)
    {
        if (failures.Count == 0)
        {
            Console.WriteLine($"PASS: {scenario}");
            return 0;
        }

        foreach (var failure in failures)
        {
            Console.Error.WriteLine($"FAIL {scenario}: {failure}");
        }

        return 1;
    }

    private sealed class ReadFileStub : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "read_file",
            Description = "Читает файл (стаб харнесса)",
            ParametersJsonSchema =
                "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}",
        };

        public Task<string> ExecuteAsync(
            string argumentsJson,
            ToolContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult("notes.txt: Shoggoth — отличный харнесс.");
    }
}