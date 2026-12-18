using System.Text.Json;
using Shoggoth.Core.IO;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Chat;

/// <summary>
/// Серверное хранение состояния композера чата агента: текст драфта + отложенные
/// вложения (COMPOSER_STATE.md, паттерн QP DraftKeeper/SessionDraftStore). Сервер —
/// единственный источник истины; UI — тонкая проекция, перечитываемая при смене
/// агента (иначе переиспользуемый экземпляр компонента течёт между чатами — баг #100).
///
/// Файлы: <c>agents/&lt;id&gt;/draft/draft.txt</c> (текст, AtomicFile) и
/// <c>agents/&lt;id&gt;/draft/pending.json</c> (список <see cref="ChatAttachment"/>).
/// Пустой текст/список — файл УДАЛЯЕТСЯ («нет файла — нечего отложить»), пустые
/// файлы не плодятся. Запись best-effort: сбой хранилища (блокировка/квота/закрытый
/// проект) не роняет чат.
/// </summary>
public sealed class AgentDraftStore
{
    private const string DraftDir = "draft";
    private const string DraftFile = "draft.txt";
    private const string PendingFile = "pending.json";

    /// <summary>Дефолтный срок жизни сирот драфта (от последней активности/mtime).</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(7);

    // Манифест — внутренний файл (не wire-формат истории): имена свойств как есть.
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IAgentStore _store;

    public AgentDraftStore(IAgentStore store) => _store = store;

    private string DraftPath(string agentId) =>
        _store.ResolveAgentPath(agentId, Path.Combine(DraftDir, DraftFile));

    private string PendingPath(string agentId) =>
        _store.ResolveAgentPath(agentId, Path.Combine(DraftDir, PendingFile));

    // ── Текст драфта ─────────────────────────────────────────────────────────

    /// <summary>Текст драфта. null — драфта нет (файла нет или он пуст).</summary>
    public string? LoadDraft(string agentId)
    {
        try
        {
            var path = DraftPath(agentId);
            if (!File.Exists(path))
            {
                return null;
            }
            var text = File.ReadAllText(path);
            return text.Length == 0 ? null : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Сохранить драфт (атомарно). Пустой текст — то же, что <see cref="ClearDraft"/>.</summary>
    public void SaveDraft(string agentId, string text)
    {
        if (_store.IsClosed)
        {
            return;
        }
        if (string.IsNullOrEmpty(text))
        {
            ClearDraft(agentId);
            return;
        }
        try
        {
            AtomicFile.WriteAllText(DraftPath(agentId), text);
        }
        catch
        {
            // Драфт best-effort: сбой записи не роняет чат.
        }
    }

    /// <summary>Удалить драфт (отправлен или очищен).</summary>
    public void ClearDraft(string agentId)
    {
        if (_store.IsClosed)
        {
            return;
        }
        TryDelete(DraftPath(agentId));
    }

    // ── Отложенные вложения ──────────────────────────────────────────────────

    /// <summary>Список неотправленных вложений. Пустой — манифеста нет или он битый.</summary>
    public List<ChatAttachment> LoadPending(string agentId)
    {
        try
        {
            var path = PendingPath(agentId);
            if (!File.Exists(path))
            {
                return [];
            }
            return JsonSerializer.Deserialize<List<ChatAttachment>>(File.ReadAllText(path), Json) ?? [];
        }
        catch
        {
            // Битый манифест — «нечего откладывать», чат не роняем.
            return [];
        }
    }

    /// <summary>Сохранить список отложенных вложений. Пустой список — файл удаляется.</summary>
    public void SavePending(string agentId, IReadOnlyList<ChatAttachment> list)
    {
        if (_store.IsClosed)
        {
            return;
        }
        if (list.Count == 0)
        {
            ClearPending(agentId);
            return;
        }
        try
        {
            AtomicFile.WriteAllText(PendingPath(agentId), JsonSerializer.Serialize(list, Json));
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>Удалить манифест отложенных (всё отправлено).</summary>
    public void ClearPending(string agentId)
    {
        if (_store.IsClosed)
        {
            return;
        }
        TryDelete(PendingPath(agentId));
    }

    /// <summary>
    /// Снять один отложенный чип (✕): удалить файл из uploads/ и строку из
    /// манифеста. Файл удаляется ТОЛЬКО если он ещё в манифесте (= отложен, не
    /// отправлен): если другой таб уже отправил его (ClearPending при отправке),
    /// файл ссылается из истории — удаление сломало бы отправленное сообщение.
    /// </summary>
    public void DropPending(string agentId, ChatAttachment att)
    {
        if (_store.IsClosed)
        {
            return;
        }
        var pending = LoadPending(agentId);
        if (!pending.Any(p => p.Path == att.Path))
        {
            // Уже не отложен (отправлен/сброшен) — файл не трогаем (он в истории).
            return;
        }
        var uploadsDir = _store.ResolveAgentPath(agentId, AgentFileNames.UploadsDir);
        TryDelete(Path.Combine(uploadsDir, Path.GetFileName(att.Path)));
        SavePending(agentId, pending.Where(p => p.Path != att.Path).ToList());
    }

    /// <summary>
    /// Выметать сироты драфта: протухшие отложенные файлы (в манифесте, старше
    /// ttl от последней записи), .part-остатки краша и .tmp-остатки AtomicFile.
    /// Отправленные файлы не трогаем (их нет в манифесте — они в истории).
    /// Возвращает число удалённых файлов. Триггер — смена агента (дешёво, без
    /// фоновой задачи).
    /// </summary>
    public int CleanupStale(string agentId, TimeSpan ttl)
    {
        if (_store.IsClosed)
        {
            return 0;
        }

        var removed = 0;
        // Best-effort, как весь класс: чистка — уборка, не логика чата. Вызывается
        // из OnParametersSet (жизненный цикл Blazor) — гонка ФС (удаление между
        // Exists и чтением mtime, перечисление каталога) не должна ронять рендер.
        try
        {
            var uploadsDir = _store.ResolveAgentPath(agentId, AgentFileNames.UploadsDir);
            var cutoff = DateTime.UtcNow - ttl;

            // 1. Протухшие отложенные: файл старше ttl (или уже пропал) — удалить +
            //    выкинуть строку из манифеста. Свежие — оставить.
            var pending = LoadPending(agentId);
            var kept = new List<ChatAttachment>(pending.Count);
            foreach (var att in pending)
            {
                var file = Path.Combine(uploadsDir, Path.GetFileName(att.Path));
                if (File.Exists(file) && File.GetLastWriteTimeUtc(file) >= cutoff)
                {
                    kept.Add(att);
                    continue;
                }
                if (File.Exists(file))
                {
                    TryDelete(file);
                    removed++;
                }
                // Файла уже нет — достаточно выкинуть строку манифеста.
            }
            if (kept.Count != pending.Count)
            {
                SavePending(agentId, kept);
            }

            // 2. .part-остатки краша посреди записи, старше ttl.
            if (Directory.Exists(uploadsDir))
            {
                foreach (var part in Directory.EnumerateFiles(uploadsDir, "*.part"))
                {
                    if (File.GetLastWriteTimeUtc(part) < cutoff)
                    {
                        TryDelete(part);
                        removed++;
                    }
                }
            }

            // 3. .tmp-остатки AtomicFile (крах между записью и Replace) в draft/.
            //    Свежий .tmp — идущая запись, не трогаем (берём только старше ttl).
            var draftDir = _store.ResolveAgentPath(agentId, DraftDir);
            if (Directory.Exists(draftDir))
            {
                foreach (var tmp in Directory.EnumerateFiles(draftDir, "*.tmp"))
                {
                    if (File.GetLastWriteTimeUtc(tmp) < cutoff)
                    {
                        TryDelete(tmp);
                        removed++;
                    }
                }
            }
        }
        catch
        {
            // Уборка не критична: что успели — то успели, страницу не роняем.
        }

        return removed;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best-effort
        }
    }
}