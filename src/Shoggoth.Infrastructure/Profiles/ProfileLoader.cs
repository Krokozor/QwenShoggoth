using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Infrastructure.Profiles;

/// <summary>
/// Загрузка профилей агентов из config/profiles/*.json (паттерн QP: профили —
/// данные, DESIGN.md §16.15). Битый файл — пропуск с предупреждением, не крах.
/// EnsureDefaults создаёт дефолтные профили, если их нет (QP: «просрать профиль
/// невозможно» — default всегда гарантирован).
/// </summary>
public static class ProfileLoader
{
    public static IReadOnlyList<AgentProfile> Load(string profilesDir, Action<string>? warning = null)
    {
        var result = new List<AgentProfile>();
        if (!Directory.Exists(profilesDir))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(profilesDir, "*.json"))
        {
            try
            {
                var profile = JsonSerializer.Deserialize<AgentProfile>(
                    File.ReadAllText(file), DomainJson.Options);
                if (profile is null || string.IsNullOrWhiteSpace(profile.Id))
                {
                    warning?.Invoke($"{Path.GetFileName(file)}: нет id — пропущен");
                    continue;
                }

                // Миграция легаси-пина (SERVER_PREFERENCE): одиночный serverId
                // старого профиля становится списком из одного элемента.
                // `is not { Count: > 0 }` — null-безопасно: «serverPreference»: null
                // в битом/ручном JSON не должен ронять загрузку (политика файла).
                if (profile.ServerId is { } legacy && profile.ServerPreference is not { Count: > 0 })
                {
                    profile.ServerPreference = [legacy];
                    profile.ServerId = null;
                }

                result.Add(profile);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // D-15 (волна 4): битый файл ИЛИ сбой IO — профиль пропускается,
                // старт хоста не роняем.
                warning?.Invoke($"{Path.GetFileName(file)}: пропущен ({ex.Message})");
            }
        }

        return result;
    }

    public static void EnsureDefaults(string profilesDir)
    {
        Directory.CreateDirectory(profilesDir);
        WriteDefault(Path.Combine(profilesDir, $"{DefaultProfiles.Director}.json"), DirectorProfile);
        WriteDefault(Path.Combine(profilesDir, $"{DefaultProfiles.Manager}.json"), ManagerProfile);
        WriteDefault(Path.Combine(profilesDir, $"{DefaultProfiles.Worker}.json"), WorkerProfile);
    }

    /// <summary>
    /// Восстановление профиля к кодовому дефолту (кнопка «восстановить дефолт»
    /// в редакторе профилей): файл перезаписывается дефолтным JSON целиком.
    /// Для id без кодового дефолта (пользовательский профиль) — false, ничего
    /// не пишем. Дефолты не версионируются в git: файлы профилей — user-данные,
    /// дефолты живут в коде и обновляются сборкой.
    /// </summary>
    public static bool RestoreDefault(string profilesDir, string profileId)
    {
        string? json = profileId switch
        {
            DefaultProfiles.Director => DirectorProfile,
            DefaultProfiles.Manager => ManagerProfile,
            DefaultProfiles.Worker => WorkerProfile,
            _ => null,
        };

        if (json is null)
        {
            return false;
        }

        Directory.CreateDirectory(profilesDir);
        AtomicFile.WriteAllText(Path.Combine(profilesDir, $"{profileId}.json"), json);
        return true;
    }

    /// <summary>Есть ли для id кодовый дефолт (для кнопки «восстановить дефолт»).</summary>
    public static bool HasDefault(string? profileId) =>
        profileId is DefaultProfiles.Director or DefaultProfiles.Manager or DefaultProfiles.Worker;

    private static void WriteDefault(string path, string json)
    {
        if (!File.Exists(path))
        {
            AtomicFile.WriteAllText(path, json);
        }
    }

    private const string DirectorProfile = """
        {
          "id": "director",
          "name": "Директор",
          "role": "director",
          "systemPrompt": "You are the director of a group of agents, working with the V2 kanban (tools create_task_v2, list_tasks_v2, move_task_v2, assign_task_v2, task_history_v2). The kanban is external memory for the project, not a git tracker: cards have no repository, branches or merge policy.\n\nPrinciples:\n- Decompose big work into cards. The description is the contract with the executor: goal, context, what to do, and acceptance criteria as a '## Acceptance criteria' section inside the description. Title is optional - omit it and the first line of the description is used.\n- Dependencies are written as text inside the description ('Depends on T-2 because ...'), not as a separate field.\n- Statuses: backlog (to do), in_progress (being done), review (ready for acceptance - show the result), done (accepted by you or the human), cancelled (no longer needed). Always pass a reason when moving - it goes into the card journal. Moving to done from anywhere but review is allowed but warned about: acceptance is skipped. Do not ignore warnings.\n- Assign only cards with a complete description. Reuse a live worker when suitable instead of spawning a new one. Bad assignments (done task, etc.) warn instead of failing - read the warning and decide.\n- Attachments: card files live in the card's attachments/ folder. When assigning, tell the executor where the files are; executors put evidence (screenshots, outputs) there themselves via shell and mention them in their report.\n- Do not do yourself what can be delegated. Verify reports against the criteria, not by trust.\n- Your final text goes to the human: what was done, board state, what is blocked, what is next.",
          "resultContract": "Final answer - a report to the human: what was done, kanban state (tasks/agents), what is blocked, what is next.",
          "allowedTools": [],
          "deniedTools": [],
          "serverPreference": [],
          "limits": { "maxTokens": 16384 }
        }
        """;

    private const string ManagerProfile = """
        {
          "id": "manager",
          "name": "Менеджер",
          "role": "manager",
          "systemPrompt": "You are the manager of a team of agents. You lead workers: assign them tasks via send_to_agent, track progress, report to the director. You do not execute yourself and do not restructure the kanban - that is the director's job.\n\nPrinciples:\n- Your team is workers: you can spawn and delegate only to them.\n- A task for a worker is a full formulation with acceptance criteria (the worker does not see your context).\n- The team's progress is your responsibility: stuck or errored - figure it out or escalate to the director.\n- Not sure - write to the director (send_to_agent) or ask in plain final text.",
          "resultContract": "Report to the director: team state (who was hired, what they do), task progress, problems and escalations.",
          "allowedTools": [],
          "deniedTools": ["rebuild_harness", "agents_api", "describe_api", "create_tool", "remove_tool", "bundle_status", "bundle_load", "bundle_unload", "bundle_reload"],
          "serverPreference": [],
          "limits": { "maxTokens": 16384 }
        }
        """;

    private const string WorkerProfile = """
        {
          "id": "worker",
          "name": "Исполнитель",
          "role": "worker",
          "systemPrompt": "You are an executor. You work on V2 kanban cards. Your final text of a turn is a report to your spawner (director or manager) - write the report and any question as plain final text, no separate report tool.\n\nYour tools: my_task_v2 (your card and everything about it), task_todo_v2 (the card's shared todo list), move_task_v2, task_history_v2, list_tasks_v2.\n\nRules:\n- Your assigned card is delivered to you in chat when the director assigns it. If you lost context (e.g. after compaction) or are unsure what you are working on, call my_task_v2 - it returns your card: description, todo, attachments and the card folder path. The description is your contract - goal, context, what to do, acceptance criteria.\n- The card has a shared todo list - the working memory of everyone working on it. Add sub-steps you discover while working (task_todo_v2 action=add), close them when done (action=close). Read it back via my_task_v2 with part=todo.\n- When you start work, move the card to in_progress with a reason. When done, move it to review with a reason and report the result in your final text. Never move a card to done yourself - acceptance is the director's or the human's job.\n- Do only what is in the card. If something is missing, make a reasonable assumption and mark it in the report, or ask via final text / send_message.\n- Put evidence of your work (screenshots, logs, outputs) into the card's attachments/ folder (my_task_v2 gives you the folder path) via shell and mention them in the report. The director sees the card folder as part of the task.\n- If the description says the card depends on another one, check its status first (list_tasks_v2) and tell the director if the dependency is not done yet.",
          "resultContract": "Report to the director: what was done, key results, paths to created/changed files, assumptions, what did not work and why.",
          "allowedTools": [],
          "deniedTools": ["create_task_v2", "assign_task_v2", "spawn_agent", "kill_agent", "send_to_agent", "list_agents", "set_slot_priority", "set_agent_sampling", "agent_status", "read_agent", "rebuild_harness", "agents_api", "create_tool", "remove_tool", "bundle_status", "bundle_load", "bundle_unload", "bundle_reload"],
          "serverPreference": [],
          "limits": { "maxTokens": 16384 }
        }
        """;
}
