using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Management;
using Shoggoth.Infrastructure.Llm;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Harness;

/// <summary>
/// Сценарии харнесса (DESIGN.md §16.18). Ассерт по внешнему эффекту
/// (файл создан/прочитан, чанки сошлись), а не по поведению модели.
/// </summary>
public static class Scenarios
{
    /// <summary>Round-trip хранилища: карточка V2 (JsonV2CardStore) + DomainEvent через FileEventLog.</summary>
    public static async Task<int> StorageRoundtrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "shoggoth_harness_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JsonFileStore(root);
            var log = new FileEventLog(store);
            var boardDir = Path.Combine(root, "board-v2");
            var failures = new List<string>();

            // Карточка V2: создание → «рестарт» (новый экземпляр стора на той же
            // папке) → чтение обратно. Проверяем, что запись на диск переживает
            // новый экземпляр сервиса.
            var created = new V2KanbanService(new JsonV2CardStore(boardDir))
                .Create("storage-roundtrip", "harness", title: "Smoke");
            var reloaded = new V2KanbanService(new JsonV2CardStore(boardDir)).Find(created.Id);
            if (reloaded is null)
            {
                failures.Add("карточка не выжила round-trip");
            }
            else if (reloaded.Status != CardStatus.Backlog)
            {
                failures.Add("status не выжил round-trip");
            }

            // Смена статуса переживает «рестарт» (атомарная запись на диск).
            new V2KanbanService(new JsonV2CardStore(boardDir))
                .Move(created.Id, CardStatus.InProgress, "harness");
            var afterMove = new V2KanbanService(new JsonV2CardStore(boardDir)).Find(created.Id);
            if (afterMove?.Status != CardStatus.InProgress)
            {
                failures.Add("перемещение не пережало «рестарт»");
            }

            // Журнал событий: append → read → seq.
            log.Append(new DomainEvent { Type = "task.created", Actor = "harness" });
            var events = log.Read();
            if (events.Count != 1 || events[0].Seq != 1 || events[0].Type != "task.created")
            {
                failures.Add($"событие: seq/type разошлись (count={events.Count})");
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

            var tools = new InMemoryToolRegistry();
            tools.Register(new ReadFileStub());

            var llm = new ScriptedLlmClient();
            llm.EnqueueToolCall("read_file", "{\"path\":\"notes.txt\"}");
            llm.EnqueueText("Прочитал notes.txt, всё хорошо");

            var slots = new SlotManager(
                [new ServerEndpoint { Id = "local", BaseUrl = "http://local/v1" }],
                _ => llm);

            var supervisor = new AgentSupervisor(tools, events, slots);
            supervisor.RegisterProfile(new AgentProfile
            {
                Id = "worker",
                Name = "Worker",
                SystemPrompt = "Ты — исполнитель. Прочитай файл и отчитайся.",
                AllowedTools = ["read_file"],
            });

            var workerId = supervisor.Spawn("worker", "Worker-1");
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
            var agentStore = new FileAgentStore(store);
            var tools = new InMemoryToolRegistry();
            var llm = new ScriptedLlmClient();
            llm.EnqueueText("Отчёт сохранён");
            var slots = new SlotManager(
                [new ServerEndpoint { Id = "local", BaseUrl = "http://local/v1" }],
                _ => llm);

            var supervisor = CreateSupervisor(tools, events, slots, agentStore);
            var workerId = supervisor.Spawn("worker", "Worker-1");
            await supervisor.RunTurnAsync(workerId);

            var failures = new List<string>();
            // Авто-перехода в Review нет (DIRECTOR_PROTOCOL, волна 1) — карточку
            // двигает директор вручную; ход воркера её не трогает.

            // «рестарт»: новый супервайзер на том же сторе
            var restarted = CreateSupervisor(tools, events, slots, agentStore);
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

    private static AgentSupervisor CreateSupervisor(
        InMemoryToolRegistry tools,
        FileEventLog events,
        SlotManager slots,
        FileAgentStore agentStore)
    {
        var supervisor = new AgentSupervisor(tools, events, slots, agentStore);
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
        Console.Error.WriteLine("Доступные: storage-roundtrip, scripted-llm, agent-turn, persistence");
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