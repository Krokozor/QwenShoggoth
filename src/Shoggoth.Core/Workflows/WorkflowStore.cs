using Shoggoth.Core.IO;
using Shoggoth.Core.Serialization;
using System.Text.Json;

namespace Shoggoth.Core.Workflows;

/// <summary>
/// Хранилище шаблонов команды (<c>config/workflows/&lt;id&gt;.json</c>, TEAM_SETUP).
/// Глобальные воркфлоу рядом с профилями (версионируются в git). Имя файла = id
/// шаблона. Чтение — <see cref="Load"/> (битый файл — пропуск с предупреждением,
/// не крах, паттерн ProfileLoader); запись/удаление — здесь.
/// </summary>
public static class WorkflowStore
{
    /// <summary>
    /// Id безопасен как имя файла: латиница, цифры, '-', '_'. Иначе '../evil'
    /// вывел бы запись за пределы config/workflows (как ProfileStore.IsValidId).
    /// </summary>
    public static bool IsValidId(string id) =>
        id.Length > 0
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string PathFor(string workflowsDir, string id)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException(
                $"Недопустимый id воркфлоу '{id}' (допустимы: латиница, цифры, '-', '_')",
                nameof(id));
        }

        return Path.Combine(workflowsDir, $"{id}.json");
    }

    public static IReadOnlyList<WorkflowTemplate> Load(
        string workflowsDir, Action<string>? warning = null)
    {
        var result = new List<WorkflowTemplate>();
        if (!Directory.Exists(workflowsDir))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(workflowsDir, "*.json"))
        {
            try
            {
                var template = JsonSerializer.Deserialize<WorkflowTemplate>(
                    File.ReadAllText(file), DomainJson.Options);
                if (template is null || string.IsNullOrWhiteSpace(template.Id))
                {
                    warning?.Invoke($"{Path.GetFileName(file)}: нет id — пропущен");
                    continue;
                }

                result.Add(template);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Битый файл или сбой IO не роняют старт хоста — пропускаем.
                warning?.Invoke($"{Path.GetFileName(file)}: пропущен ({ex.Message})");
            }
        }

        return result;
    }

    public static void Save(string workflowsDir, WorkflowTemplate template)
    {
        Directory.CreateDirectory(workflowsDir);
        AtomicFile.WriteAllText(
            PathFor(workflowsDir, template.Id),
            JsonSerializer.Serialize(template, DomainJson.Options));
    }

    public static bool Delete(string workflowsDir, string id)
    {
        var path = PathFor(workflowsDir, id);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}