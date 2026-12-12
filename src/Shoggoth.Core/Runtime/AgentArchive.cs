using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Архивация скачиваний при удалении агента (BROWSER.md §4.4, решение
/// владельца 2026-12-12): директор может убить агента, забыв, что тот скачал
/// что-то важное — файлы перемещаются (не копируются) в архив проекта под
/// айдишником агента, событие — в журнал. Пустая/отсутствующая помойка —
/// no-op (архив не создаётся).
/// </summary>
public static class AgentArchive
{
    /// <summary>Имя подкаталога «помойки» агента (downloads/) и корня архива.</summary>
    public const string DownloadsDirName = "downloads";

    public const string ArchiveRootName = "archive";

    /// <summary>
    /// Переместить содержимое downloadsDir в archiveDir (уникальные имена при
    /// коллизиях), записать событие agent.downloads_archived.
    /// </summary>
    /// <returns> true — если что-то перемещено. </returns>
    public static bool ArchiveDownloads(
        string downloadsDir,
        string archiveDir,
        IEventLog events,
        AgentId agentId)
    {
        if (!Directory.Exists(downloadsDir))
        {
            return false;
        }

        var entries = Directory.EnumerateFileSystemEntries(downloadsDir).ToList();
        if (entries.Count == 0)
        {
            return false;
        }

        Directory.CreateDirectory(archiveDir);
        foreach (var entry in entries)
        {
            var target = UniquePath(archiveDir, Path.GetFileName(entry));
            if (Directory.Exists(entry))
            {
                Directory.Move(entry, target);
            }
            else
            {
                File.Move(entry, target);
            }
        }

        try
        {
            Directory.Delete(downloadsDir);
        }
        catch (IOException)
        {
            // Каталог занят (кто-то держит файловый хендл) — содержимое перенесено,
            // это главное; пустой каталог безвреден.
        }

        events.Append(new DomainEvent
        {
            Type = DomainEventTypes.AgentDownloadsArchived,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = agentId.Value, archive = archiveDir, files = entries.Count },
                DomainJson.Options),
            Actor = Actors.System,
        });
        return true;
    }

    /// <summary>Путь в архиве с анти-коллизией (name, name_1, name_2, …).</summary>
    internal static string UniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 1;; i++)
        {
            candidate = Path.Combine(directory, $"{stem}_{i}{extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}