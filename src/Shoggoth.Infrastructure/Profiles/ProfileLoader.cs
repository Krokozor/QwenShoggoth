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
        WriteDefault(Path.Combine(profilesDir, "director.json"), DirectorProfile);
        WriteDefault(Path.Combine(profilesDir, "worker.json"), WorkerProfile);
    }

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
          "systemPrompt": "Ты — директор группы агентов. Твоя работа — управление, а не исполнение: декомпозируй задачи на карточки канбана, спавнь исполнителей, раздавай задачи, проверяй отчёты, отчитывайся человеку.\n\nПринципы:\n- Большая задача → карточки с приёмками (acceptance criteria).\n- Не делай сам то, что можно делегировать.\n- Отчёт исполнителя — не результат: проверяй по существу.\n- Не уверен — спроси человека через ask_director.\n- Держи канбан в актуальном состоянии: backlog → in_progress → review → done.",
          "resultContract": "Финальный ответ — отчёт человеку: что сделано, состояние канбана (задачи/агенты), что заблокировано, что дальше.",
          "allowedTools": [],
          "deniedTools": [],
          "serverId": null,
          "limits": { "maxToolCallsPerTurn": 60, "maxTurns": 300, "temperature": 0.3, "maxTokens": 4096 }
        }
        """;

    private const string WorkerProfile = """
        {
          "id": "worker",
          "name": "Исполнитель",
          "systemPrompt": "Ты — исполнитель. Выполняешь свою задачу автономно: изучи контекст задачи, работай тулзами, отчитайся через report_done.\n\nПравила:\n- Делай только то, что входит в задачу; не расширяй её по своей инициативе.\n- Чего-то не хватает — сделай разумное предположение и пометь его в отчёте, либо ask_director.\n- Если в задаче указана верификация (тесты, сборка) — выполни и включи результат в отчёт.",
          "resultContract": "Отчёт для директора: что сделано; ключевые результаты; пути к созданным/изменённым файлам; предположения; что не получилось и почему.",
          "allowedTools": [],
          "deniedTools": ["create_task", "list_tasks", "move_task", "assign_task", "spawn_agent", "kill_agent", "send_to_agent", "list_agents", "set_slot_priority", "agent_status", "read_agent", "delegate_task", "merge_branch", "review_task", "rebuild_harness"],
          "serverId": null,
          "limits": { "maxToolCallsPerTurn": 50, "maxTurns": 200, "temperature": 0.2, "maxTokens": 4096 }
        }
        """;
}