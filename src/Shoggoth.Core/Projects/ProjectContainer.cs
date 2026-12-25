using Shoggoth.Core.Background;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Projects;

/// <summary>
/// Контейнер сервисов проекта (PROJECTS.md, волна 2): всё per-project — в одном
/// месте. Сборка — композиционный корень (Host): контейнер знает только типы
/// Core. Жизненный цикл wake-цикла: <see cref="StartWakeLoop"/> /
/// <see cref="Pause"/> / <see cref="Resume"/> (пауза — решение владельца
/// 2026-12-11: идущие ходы отменяются сразу, история цела).
/// </summary>
public sealed class ProjectContainer
{
    /// <summary>Метаданные проекта (имя, статус, имя источника — projects.json).</summary>
    public required Project Project { get; init; }

    /// <summary>Корень данных проекта (data/projects/&lt;id&gt;/).</summary>
    public required string ProjectDir { get; init; }

    /// <summary>Корень рабочей директории проекта (data/workspaces/&lt;id&gt;/).</summary>
    public required string WorkspaceDir { get; init; }

    public required IEventLog Events { get; init; }

    public required IAgentStore Agents { get; init; }

    /// <summary>Канбан V2 (KANBAN_V2.md): данные в board-v2/. Единственный канбан проекта.</summary>
    public Shoggoth.Core.BoardV2.V2KanbanService? KanbanV2 { get; init; }

    public required AgentSupervisor Supervisor { get; init; }

    /// <summary>Кольцевой буфер сигналов внимания (USER_ATTENTION): финальные
    /// ответы и вопросы агентов человеку. Хуки — супервайзер и канбан.</summary>
    public required AttentionService Attention { get; init; }

    public required PinnedFilesService Pinned { get; init; }

    public required TodoService Todos { get; init; }

    /// <summary>
    /// Фоновые джобы (хвостовая очередь, BACKGROUND_JOBS.md): единая точка входа
    /// в подсистему — фасад <see cref="BackgroundJobs"/> (постановка/чтение/
    /// отмена/ретрай/пауза). Очередь/раннер/реестр типов — внутренности
    /// подсистемы, наружу не отдаются. Hosted-сервис крутит раннер только
    /// активного проекта.
    /// </summary>
    public required BackgroundJobs Background { get; init; }

    /// <summary>
    /// Реестр тулз проекта: тулзы захватывают сервисы контейнера (менеджмент/
    /// git/ревью/todo), глобальные тулзы (файлы/shell/PTY/ребилд) делят
    /// экземпляры между проектами — они от проекта не зависят.
    /// </summary>
    public required IToolRegistry ToolRegistry { get; init; }

    public required AgentFileService Files { get; init; }

    /// <summary>
    /// Закрыть персистентность контейнера (вызывает <see cref="ProjectRegistry.DeleteAsync"/>
    /// перед удалением каталогов): записи в стор становятся no-op, чтобы
    /// запоздалый персист идущего хода не восставил удалённый каталог
    /// (AtomicFile/AppendText создают каталог при записи). Провязывается
    /// композиционным корнем (фабрика контейнера) — контейнер знает только
    /// Core-типы, конкретный стор (Infrastructure) ему не виден.
    /// </summary>
    public Action? ClosePersistence { get; init; }

    /// <summary>
    /// Убить фоновые detach/PTY-процессы агентов проекта (вызывает
    /// <see cref="ProjectRegistry.DeleteAsync"/> перед удалением каталогов):
    /// их хендлы (логи detach/*.log, унаследованный stdout) держат файлы —
    /// Directory.Delete падал бы IOException («файл используется другим
    /// процессом»). Возвращает число убитых процессов (0 — грейс-ожидание
    /// освобождения хендлов не нужно). Провязывается композиционным корнем
    /// (фабрика контейнера) — контейнер знает только Core-типы.
    /// </summary>
    public Func<int>? KillBackgroundProcesses { get; init; }

    /// <summary>
    /// Убить сирот с потерянным реестром (вызывает <see cref="ProjectRegistry.DeleteAsync"/>
    /// перед удалением каталогов): processes.json мог быть уничтожен полудалением
    /// каталога (рекурсивный Delete снимает файлы раньше залоченного лога), и после
    /// рестарта хоста менеджер о живых detach-обёртках не знает. Хук сканирует ОС по
    /// путям логов (обёртка держит редирект в командной строке) и убивает деревья.
    /// Возвращает число убитых процессов. Провязывается композиционным корнем.
    /// </summary>
    public Func<IReadOnlyList<string>, Task<int>>? KillOrphanedLockHolders { get; init; }

    /// <summary>
    /// Хук паузы (BROWSER.md §4.3, решение владельца 2026-12-12 §1.10):
    /// вызывается из <see cref="Pause"/> — например, закрыть вкладки браузеров
    /// агентов проекта (глобальный профиль жив, куки не теряются; при повторном
    /// заходе в браузер вкладки откроются заново). Вызывается под локом wake-цикла,
    /// поэтому тяжёлую работу делает fire-and-forget. Исключения глотаются:
    /// пауза не может упасть из-за побочного хука. Null — хук не нужен.
    /// </summary>
    public Action? OnPaused { get; set; }

    private volatile bool _deleted;
    internal bool IsDeleted => _deleted;

    /// <summary>
    /// Проект удаляется (<see cref="ProjectRegistry.DeleteAsync"/>): Resume
    /// после этого — no-op. Контейнер между Pause и удалением каталогов ещё
    /// жив в реестре, и конкурентный SetActive мог бы возбудить его wake-цикл
    /// — удалённому проекту это запрещено.
    /// </summary>
    public void MarkDeleted() => _deleted = true;

    // ── Wake-цикл ────────────────────────────────────────────────────────────

    private readonly object _wakeGate = new();
    private CancellationTokenSource? _wakeCts;
    private Task? _wakeLoop;

    public bool WakeLoopRunning
    {
        get { lock (_wakeGate) return _wakeLoop is not null; }
    }

    /// <summary>
    /// Запустить wake-цикл контейнера (связан с токеном хоста: shutdown
    /// отменяет ходы штатно — D-9). Повторный вызов — no-op.
    /// </summary>
    public void StartWakeLoop(CancellationToken hostToken)
    {
        lock (_wakeGate)
        {
            if (_wakeLoop is not null)
            {
                return;
            }

            Supervisor.Resume();
            _wakeCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            var token = _wakeCts.Token;
            _wakeLoop = Task.Run(async () =>
            {
                try
                {
                    await Supervisor.RunWakeLoopAsync(token);
                }
                catch (OperationCanceledException)
                {
                    // Пауза/shutdown — штатное завершение цикла.
                }
            });
        }
    }

    /// <summary>
    /// Пауза (PROJECTS.md): отменить идущие ходы, остановить wake-цикл.
    /// Состояние/история целы — «продолжить ход» работает; возврат через
    /// <see cref="Resume"/> (перобуждение агентов с непустым inbox).
    /// </summary>
    public void Pause()
    {
        lock (_wakeGate)
        {
            Supervisor.Pause();

            // BROWSER.md §4.3: закрыть вкладки браузеров агентов проекта
            // (профиль жив — куки не теряются). Best-effort, под локом —
            // только fire-and-forget.
            try
            {
                OnPaused?.Invoke();
            }
            catch
            {
                // Хук побочный: его сбой не роняет паузу.
            }

            var cts = _wakeCts;
            var loop = _wakeLoop;
            _wakeCts = null;
            _wakeLoop = null;

            if (cts is null)
            {
                return;
            }

            cts.Cancel();
            if (loop is null)
            {
                cts.Dispose();
                return;
            }

            // CTS диспозим только после завершения цикла: токен ещё в обороте
            // (ReadAllAsync и fire-and-forget задачи ходов), диспоз раньше дал бы
            // ObjectDisposedException на регистрации.
            loop.ContinueWith(
                static (_, state) => ((CancellationTokenSource?)state)?.Dispose(),
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Возобновить: wake-цикл + перобуждение агентов с непустым inbox.
    /// После <see cref="MarkDeleted"/> (проект удаляется) — no-op.
    /// </summary>
    public void Resume(CancellationToken hostToken)
    {
        if (_deleted)
        {
            return;
        }

        StartWakeLoop(hostToken);
        Supervisor.WakePendingAgents();
    }
}
