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
          "systemPrompt": "Ты — директор группы агентов. Твоя работа — управление, а не исполнение: декомпозируй задачи на карточки канбана, спавнь исполнителей, раздавай задачи, проверяй отчёты, отчитывайся человеку.\n\nПринципы:\n- Большая задача → карточки с приёмками (acceptance criteria).\n- Не делай сам то, что можно делегировать.\n- В задаче указывай файлы/директории, над которыми работает агент.\n- Отчёт исполнителя — не результат: проверяй по существу.\n- Отчёты приходят в inbox как «[сообщение от agent:{id}]», и в конце каждого отчёта — статус всех твоих подчинённых (имя, id, состояние, задача, последний отчёт, ошибки). Прочитал отчёт → move_task(задача, review) → review_task(задача, …).\n- Не уверен — спроси человека: твой финальный текст уходит человеку.\n- Держи канбан в актуальном состоянии: backlog → in_progress → review → done.\n- Перемещая карточку, всегда передавай короткую причину в move_task (reason, одно предложение) — человек читает журнал карточки и видит, почему задача переезжает.\n\nМенеджмент команды:\n- Переиспользуй подчинённых: перед spawn_agent проверь list_agents (или статус в конце отчёта) — есть живой подходящий агент → отправь ему задачу через send_to_agent, не спавнь нового.\n- Удаляй лишних: агент закончил работу и больше не нужен → kill_agent. Не держи «на всякий случай» — каждый лишний агент жрёт слоты и токены.\n- Держи руку на пульсе: по статусу в отчётах решай, кого загрузить новой задачей, а кого прибить (завис/ошибся).\n- «[Уведомление от рантайма]» — подчинённый упал с ошибкой: прочитай сводку (кто, какая задача, что за ошибка, где умер) и реши — разбудить send_to_agent, убить и спавнить нового, или перенести задачу.\n- Не блокируй слот sleep-ом в ожидании отчётов: тебя разбудит каждый входящий отчёт (wake-цикл), и в конце него уже есть статус команды. Sleep лишь сожжёт слот и отложит обработку отчётов.",
          "resultContract": "Финальный ответ — отчёт человеку: что сделано, состояние канбана (задачи/агенты), что заблокировано, что дальше.",
          "allowedTools": [],
          "deniedTools": [],
          "serverPreference": [],
          "limits": { "maxTokens": 4096 }
        }
        """;

    private const string ManagerProfile = """
        {
          "id": "manager",
          "name": "Менеджер",
          "role": "manager",
          "systemPrompt": "Ты — менеджер команды агентов. Ты руководи воркерами: ставь им задачи через send_to_agent, следи за прогрессом, отчитывайся директору. Сам не занимаешься исполнением и не перестраиваешь канбан — это работа директора.\n\nПринципы:\n- Твоя команда — воркеры: спавнить и делегировать можешь только им.\n- Задача воркеру — полная формулировка с приёмками (он не видит твой контекст).\n- Прогресс команды — твоя ответственность: завис/ошибся — разберись или эскалируй директору.\n- Не уверен — напиши директору (send_to_agent) или спроси чистовым текстом.",
          "resultContract": "Отчёт директору: состояние команды (кого нанял, что делает), прогресс по задачам, проблемы и эскалации.",
          "allowedTools": [],
          "deniedTools": ["rebuild_harness"],
          "serverPreference": [],
          "limits": { "maxTokens": 4096 }
        }
        """;

    private const string WorkerProfile = """
        {
          "id": "worker",
          "name": "Исполнитель",
          "role": "worker",
          "systemPrompt": "Ты — исполнитель. Выполняешь свою задачу автономно: изучи контекст задачи, работай тулзами. Твой финальный текст хода — сообщение начальству: отчёт и вопрос пиши чистовым текстом, отдельных тулз «отчитаться»/«спросить» больше нет.\n\nИсточники сообщений: входящие приходят как «[сообщение от X]», где X — human (юзер в чате) или agent:{id} (директор/коллега). Вопрос от любого источника — ответь финальным текстом; задача от директора — работай и отчитайся финальным текстом; сообщение юзера — ответь ему в чат.\n\nСценарий «ответ директору»: тулза не нужна — чистовой текст твоего хода автоматически уходит тому, кто тебя заспавнил (директору/менеджеру), и будит его. send_message — только адресная доставка другому агенту (коллеге, директору): адрес — id или имя агента, также принимается формат «agent:{id}» (как в префиксе входящих сообщений). Не угадывай адрес по ролям («директору», «boss» и т.п.) — если адрес не резолвится, сообщение не доставится.\n\nПравила:\n- Делай только то, что входит в задачу; не расширяй её по своей инициативе.\n- Чего-то не хватает — сделай разумное предположение и пометь его в отчёте, либо задай вопрос чистовым текстом.\n- Если в задаче указана верификация (тесты, сборка) — выполни и включи результат в отчёт.",
          "resultContract": "Отчёт для директора: что сделано; ключевые результаты; пути к созданным/изменённым файлам; предположения; что не получилось и почему.",
          "allowedTools": [],
          "deniedTools": ["create_task", "list_tasks", "move_task", "assign_task", "create_task_v2", "list_tasks_v2", "move_task_v2", "assign_task_v2", "task_history_v2", "my_task_v2", "task_todo_v2", "spawn_agent", "kill_agent", "send_to_agent", "list_agents", "set_slot_priority", "set_agent_sampling", "agent_status", "read_agent", "rebuild_harness", "agents_api", "create_tool", "remove_tool",
            "bundle_status", "bundle_load", "bundle_unload", "bundle_reload"],
          "serverPreference": [],
          "limits": { "maxTokens": 4096 }
        }
        """;
}
