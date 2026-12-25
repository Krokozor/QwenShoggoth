using Shoggoth.Core.Agents;
using Shoggoth.Core.Notifications;

namespace Shoggoth.Core.Projects;

/// <summary>
/// Реестр проектов (PROJECTS.md): жизненный цикл контейнеров (создание /
/// переключение / переименование / удаление), резолв «агент → проект»,
/// активный проект. Сборка контейнеров — фабрика, инжектится композиционным
/// корнем (Host); реестр знает только типы Core.
///
/// Пауза/возобновление — решение владельца 2026-12-11: переключение ставит
/// предыдущий проект на паузу (ходы отменяются, wake-цикл останавливается),
/// возврат — возобновление. Архивации нет: проект либо существует, либо
/// удаляется вместе с чатами.
/// </summary>
public sealed class ProjectRegistry
{
    private readonly IProjectStore _store;
    private readonly Func<Project, ProjectContainer> _factory;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProjectContainer> _containers = new(StringComparer.Ordinal);

    private ProjectContainer? _active;
    private CancellationToken _hostToken;

    /// <summary>Активный проект сменился (пауза/возобновление/создание/удаление).</summary>
    public event Action? ActiveChanged;

    /// <summary>Состав проектов изменился (создание/удаление/переименование).</summary>
    public event Action? ContainersChanged;

    /// <summary>
    /// #122: доска сообщений. Если запись project.json не удалась — сюда
    /// падает красное уведомление (память остаётся основным стейтом, отката
    /// нет, но юзер должен знать, что персист не прошёл). Null — тесты/дефолты.
    /// </summary>
    public NotificationService? Notifications { get; set; }

    public ProjectRegistry(
        IProjectStore store,
        Func<Project, ProjectContainer> factory)
    {
        _store = store;
        _factory = factory;
    }

    /// <summary>
    /// #122: сохранить метаданные проекта. Память — основной стейт, диск — лишь
    /// сериализация для восстановления после рестарта. При сбое записи ничего не
    /// откатываем и НЕ влияем на результат вызывающего: тулза отражает состояние
    /// рантайма, а не диска (сбой персиста — забота уведомления и ретрая, а не
    /// результата операции). Честно сигналём юзеру красным на доске, логируем для
    /// диагностики, а запись повторится при следующей мутации или в FlushAll на
    /// выключении.
    /// </summary>
    private void SaveProject(Project project)
    {
        try
        {
            _store.Save(project);
        }
        catch (Exception ex)
        {
            Notifications?.Post(
                "Projects",
                NotificationSeverity.Error,
                $"Не удалось сохранить проект «{project.Name}» — запись на диск не удалась: {ex.Message}");
            Console.Error.WriteLine($"[registry] сбой сохранения проекта {project.Id}: {ex.Message}");
        }
    }

    public ProjectContainer? Active
    {
        get { lock (_gate) return _active; }
    }

    public IReadOnlyList<ProjectContainer> Containers
    {
        get { lock (_gate) return _containers.Values.ToList(); }
    }

    public void WithActiveProject(ProjectContainer owner, Action action)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(owner, _active) || owner.IsDeleted ||
                !ReferenceEquals(_containers.GetValueOrDefault(owner.Project.Id), owner))
                throw new InvalidOperationException("Проект сменился или удалён. Запись отменена.");
            action();
        }
    }

    /// <summary>Токен хоста для wake-циклов (shutdown отменяет ходы штатно, D-9).</summary>
    public void SetHostToken(CancellationToken token)
    {
        lock (_gate) _hostToken = token;
    }

    /// <summary>
    /// Стартовая загрузка: собрать контейнеры из индекса, выбрать активный
    /// (последний активированный по LastActiveAt; при равенстве — первый по id),
    /// зафиксировать статусы в индексе. Wake-цикл НЕ запускается — хост вызывает
    /// <see cref="StartActiveWakeLoop"/> после RestoreSessions и бустрапа
    /// директоров (иначе wake для ещё не восстановленных сессий пуст).
    /// </summary>
    /// <returns>Число загруженных проектов.</returns>
    public int LoadAll()
    {
        lock (_gate)
        {
            _containers.Clear();
            foreach (var project in _store.LoadAll())
            {
                _containers[project.Id] = _factory(project);
            }

            if (_containers.Count == 0)
            {
                _active = null;
                return 0;
            }

            var active = _containers.Values
                .OrderByDescending(c => c.Project.LastActiveAt ?? DateTimeOffset.MinValue)
                .ThenBy(c => c.Project.Id, StringComparer.Ordinal)
                .First();

            _active = active;

            // #145: синхронизировать состояние исполнителей с индексом — все
            // НЕактивные проекты ставим на паузу (их supervisor'ы получают
            // _paused). Иначе продолжение после ребилда
            // (ContinueAfterRebuildAsync) или прямой ход разбудят агентов
            // спящего проекта: SetActive паузит прежний активный, а при
            // первичной загрузке не паузит никто. На загрузке Pause безопасен:
            // wake-цикла и ходов ещё нет, OnPaused видит пустые сессии
            // (RestoreSessions впереди).
            foreach (var container in _containers.Values)
            {
                if (!ReferenceEquals(container, active))
                {
                    container.Pause();
                }
            }

            PersistStatuses(active.Project.Id);
            return _containers.Count;
        }
    }

    /// <summary>Запустить wake-цикл активного проекта (после бутстрапа хоста).</summary>
    public void StartActiveWakeLoop()
    {
        lock (_gate)
        {
            _active?.StartWakeLoop(_hostToken);
        }
    }

    /// <summary>
    /// Создать проект: контейнер через фабрику → индекс → бустрап директора → сделать
    /// активным (предыдущий — на паузу). Имя задано → user (авто-именование не
    /// тронет); пустое → временное «Проект N» (nameSource: pending — переименует
    /// авто-именование, PROJECTS.md «Именование», волна 4).
    /// </summary>
    /// <param name="name">Имя проекта (пустое — временное «Проект N»).</param>
    /// <param name="workDir">
    /// Папка проекта (PROJECTS.md «Рабочая папка»): корень, где команда херачит.
    /// Валидируется ДО создания (битый путь → InvalidOperationException, проект не
    /// создаётся); пустая — папка не задаётся (директор/владелец укажет позже).
    /// </param>
    public ProjectContainer Create(string? name = null, string? workDir = null)
    {
        lock (_gate)
        {
            // Папка валидируется до создания: не плодим проект с битым путём.
            string? fullWorkDir = null;
            if (!string.IsNullOrWhiteSpace(workDir))
            {
                fullWorkDir = Path.GetFullPath(workDir.Trim());
                if (!Directory.Exists(fullWorkDir))
                {
                    throw new InvalidOperationException(
                        $"Папка проекта не существует: {fullWorkDir}");
                }
            }

            var hasName = !string.IsNullOrWhiteSpace(name);
            var project = new Project
            {
                Id = Project.NewId(),
                Name = hasName ? name!.Trim() : NextProvisionalName(),
                NameSource = hasName ? ProjectNameSource.User : ProjectNameSource.Pending,
                Status = ProjectStatus.Paused,
                WorkDir = fullWorkDir,
            };

            var container = _factory(project);
            _containers[project.Id] = container;
            SaveProject(project);

            EnsureDirector(container);
            SetActive(project.Id);
            ContainersChanged?.Invoke();
            return container;
        }
    }

    /// <summary>
    /// Применить авто-сгенерированное имя (джоба project_name, PROJECTS.md
    /// «Именование»): только если проект ещё ждёт именования (nameSource:
    /// pending) — переименование пользователя выигрывает (джоба завершится
    /// тихо, false).
    /// </summary>
    public bool ApplyAutoName(string projectId, string name)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var container)
                || container.Project.NameSource != ProjectNameSource.Pending)
            {
                return false;
            }

            container.Project.Name = name;
            container.Project.NameSource = ProjectNameSource.Auto;
            SaveProject(container.Project);
            ContainersChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Переименовать проект. Имя пользователя всегда выигрывает у авто-
    /// именования (nameSource → user; PROJECTS.md «Именование»).
    /// </summary>
    public bool Rename(string projectId, string name)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var container))
            {
                return false;
            }

            container.Project.Name = name;
            container.Project.NameSource = ProjectNameSource.User;
            SaveProject(container.Project);
            ContainersChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Задать папку проекта (PROJECTS.md «Рабочая папка»): где проект «херачит».
    /// Путь должен существовать (тулза/UI не создают папки — осознанный выбор).
    /// Пустая строка снимает папку (null). Папка — единственная рабочая директория
    /// всех агентов проекта (#123) и их контекст (блок в промпте).
    /// </summary>
    public bool SetWorkDir(string projectId, string? workDir)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var container))
            {
                return false;
            }

            string? full = null;
            if (!string.IsNullOrWhiteSpace(workDir))
            {
                full = Path.GetFullPath(workDir.Trim());
                if (!Directory.Exists(full))
                {
                    throw new InvalidOperationException(
                        $"Папка проекта не существует: {full}");
                }
            }

            container.Project.WorkDir = full;
            SaveProject(container.Project);
            ContainersChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Переключить активный проект: предыдущий — на паузу (ходы отменяются,
    /// wake-цикл останавливается), новый — возобновить (wake-цикл + агенты
    /// с непустым inbox). Статусы персистятся в индексе.
    /// </summary>
    public bool SetActive(string projectId)
    {
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out var target))
            {
                return false;
            }

            if (ReferenceEquals(_active, target))
            {
                return true;
            }

            _active?.Pause();

            _active = target;
            target.Project.LastActiveAt = DateTimeOffset.UtcNow;
            PersistStatuses(projectId);
            target.Resume(_hostToken);
            ActiveChanged?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Таймаут ожидания затихания ходов при удалении (тот же горизонт,
    /// что и у AgentSupervisor.Kill): дальше — best effort, персист
    /// запоздалых ходов глушится ClosePersistence.
    /// </summary>
    private static readonly TimeSpan DeleteQuiesceTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Грейс-пауза после kill фоновых detach/PTY-процессов: ОС освобождает
    /// их хендлы (логи detach/*.log) асинхронно — Directory.Delete без паузы
    /// может успеть до освобождения. Ретраи внутри DeleteDirectoryIfExists
    /// подстрахуют остаточную гонку.
    /// </summary>
    private static readonly TimeSpan DetachedHandleGrace = TimeSpan.FromMilliseconds(400);

    /// <summary>Попытки удаления каталога и пауза между ними (хендлы).</summary>
    private const int DeleteAttempts = 4;
    private const int DeleteAttemptDelayMs = 250;

    /// <summary>
    /// Удалить проект вместе с данными (решение владельца 2026-12-11: чаты,
    /// борд, закреплённые файлы, ворктри). Пауза → затихание → kill фоновых
    /// процессов → каталоги → индекс.
    /// Git-ветки (task/*, agents/*) остаются в репозитории: несолитая работа
    /// видна оператору (философия D-5). Если удалён активный — переключение
    /// на следующий (по LastActiveAt); проектов не осталось — Active = null.
    /// Сбой удаления каталога бросается наружу: индекс не тронут, повтор
    /// безопасен.
    ///
    /// Асинхронность — ради затихания: Pause лишь ЗАПРАШИВАЕТ отмену ходов,
    /// их finally-блоки дописывают персистентность. Удаление каталогов до
    /// завершения ходов восставило бы их записями (AtomicFile/AppendText
    /// создают каталог) — «зомби-каталог» удалённого проекта. Поэтому:
    /// пауза → ждём идущие ходы (ограниченно) → закрываем персистентность
    /// (записи стора становятся no-op) → удаляем каталоги и индекс.
    /// </summary>
    public async Task<bool> DeleteAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ProjectContainer container;
        lock (_gate)
        {
            if (!_containers.TryGetValue(projectId, out container!))
            {
                return false;
            }

            container.Pause();
            // До удаления каталогов контейнер ещё жив в реестре —
            // конкурентный SetActive не должен возбудить его wake-цикл.
            container.MarkDeleted();
        }

        // Затихание вне лока (ожидание асинхронно; lock не переживёт await).
        await container.Supervisor.WaitForTurnsToEndAsync(
            DeleteQuiesceTimeout, cancellationToken);

        // Фоновые detach/PTY-процессы держат хендлы на лог-файлы в каталогах
        // проекта — без kill Directory.Delete упал бы IOException («файл
        // используется другим процессом»). Kill после затихания: ход мог
        // успеть заспавнить новый detach-процесс.
        var killed = container.KillBackgroundProcesses?.Invoke() ?? 0;

        // Сироты с потерянным реестром: processes.json мог быть уничтожен
        // полудалением каталога (рекурсивный Delete снимает файлы раньше
        // залоченного лога), и после рестарта хоста менеджер о живых
        // detach-обёртках не знает — KillBackgroundProcesses их не видит.
        // Ищем в ОС по путям логов: обёртка держит редирект в командной строке.
        var logPaths = EnumerateDetachedLogs(container.ProjectDir);
        if (logPaths.Count > 0 && container.KillOrphanedLockHolders is not null)
        {
            killed += await container.KillOrphanedLockHolders(logPaths);
        }

        if (killed > 0)
        {
            await Task.Delay(DetachedHandleGrace, cancellationToken);
        }

        container.ClosePersistence?.Invoke();

        lock (_gate)
        {
            DeleteDirectoryIfExists(container.ProjectDir);
            DeleteDirectoryIfExists(container.WorkspaceDir);

            _store.Delete(projectId);
            _containers.Remove(projectId);

            if (ReferenceEquals(_active, container))
            {
                _active = null;
                var next = _containers.Values
                    .OrderByDescending(c => c.Project.LastActiveAt ?? DateTimeOffset.MinValue)
                    .ThenBy(c => c.Project.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (next is not null)
                {
                    SetActive(next.Project.Id);
                }
            }

            ContainersChanged?.Invoke();
        }

        return true;
    }

    /// <summary>
    /// Унифицированный персист на выключение (ApplicationStopping): метаданные
    /// проектов + состояние и история агентов всех контейнеров. Best-effort —
    /// сбой одного проекта/агента не останавливает остальные. Это «попытка на
    /// всякий случай», чтобы последние данные не потерялись при рестарте (например,
    /// если рантайм-запись project.json не удалась — #122 — здесь ретрай).
    /// </summary>
    public void FlushAll()
    {
        foreach (var container in _containers.Values)
        {
            if (container.IsDeleted)
            {
                continue; // персистентность закрыта (DeleteAsync) — записи были бы no-op
            }

            try
            {
                SaveProject(container.Project);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[registry] сбой сохранения проекта {container.Project.Id}: {ex.Message}");
            }

            try
            {
                container.Supervisor.FlushAllState();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[registry] сбой сохранения состояния агентов {container.Project.Id}: {ex.Message}");
            }

            try
            {
                container.Supervisor.FlushAllHistory();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[registry] сбой сохранения истории агентов {container.Project.Id}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Резолв «агент → проект» (тулзы, detach-уведомления, резолв вложений):
    /// сессия ищется по живым сессиям контейнеров. Null — агент не найден.
    /// </summary>
    public ProjectContainer? FindByAgent(AgentId agentId)
    {
        lock (_gate)
        {
            foreach (var container in _containers.Values)
            {
                if (container.Supervisor.FindSession(agentId) is not null)
                {
                    return container;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Бустрап директора по всем проектам: если у супервайзера нет директора,
    /// а профиль есть — заспавнить (перенос логики Program.cs; вызывается
    /// хостом после RestoreSessions и при создании проекта).
    /// </summary>
    public void EnsureDirectors()
    {
        lock (_gate)
        {
            foreach (var container in _containers.Values)
            {
                EnsureDirector(container);
            }
        }
    }

    private void EnsureDirector(ProjectContainer container)
    {
        var supervisor = container.Supervisor;
        if (supervisor.DirectorId is null
            && supervisor.ProfileIds.Contains(DefaultProfiles.Director, StringComparer.Ordinal))
        {
            supervisor.Spawn(DefaultProfiles.Director, "Директор", persistent: true);
        }
    }

    /// <summary>
    /// Временное имя «Проект N» (N ≈ число проектов + 1), но первый N, НЕ
    /// занятый существующими проектами: счётчик по <c>_containers.Count</c>
    /// после удаления давал дубликаты («Проект 1», «Проект 2» → удалить
    /// первый → новый снова «Проект 2» — в сайдбаре два одноимённых).
    /// </summary>
    private string NextProvisionalName()
    {
        var taken = new HashSet<string>(
            _containers.Values.Select(c => c.Project.Name), StringComparer.Ordinal);
        var n = _containers.Count + 1;
        while (taken.Contains($"Проект {n}"))
        {
            n++;
        }

        return $"Проект {n}";
    }

    private void PersistStatuses(string activeId)
    {
        foreach (var (id, container) in _containers)
        {
            var status = id == activeId ? ProjectStatus.Active : ProjectStatus.Paused;
            if (container.Project.Status != status)
            {
                container.Project.Status = status;
                SaveProject(container.Project);
            }
        }
    }

    /// <summary>
    /// Пути detach/PTY-логов агентов проекта: сироты с потерянным реестром
    /// ищутся в ОС по этим путям (cmd-обёртка держит редирект лога в
    /// командной строке). Best-effort: нечитаемые подкаталоги пропускаются
    /// (IgnoreInaccessible), сбой обхода — пустой список.
    /// </summary>
    private static IReadOnlyList<string> EnumerateDetachedLogs(string projectDir)
    {
        if (!Directory.Exists(projectDir))
        {
            return [];
        }

        try
        {
            // IgnoreInaccessible: один нечитаемый подкаталог (отказ доступа /
            // reparse point) не должен обрывать ВЕСЬ обход — иначе поиск логов
            // сирот тихо возвращает пусто и полудаление каталога остаётся
            // незакрытым (SearchOption.AllDirectories бросает на первом
            // недоступном каталоге).
            return Directory
                .EnumerateFiles(projectDir, "*.log", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                })
                .Where(path =>
                {
                    var dir = Path.GetDirectoryName(path);
                    return dir is not null
                           && string.Equals(Path.GetFileName(dir), "detach", StringComparison.Ordinal);
                })
                .ToList();
        }
        catch (Exception)
        {
            // Полудалённый каталог / отказ доступа — поиск best-effort.
            return [];
        }
    }

    /// <summary>
    /// Удалить каталог с ретраями: хендлы убитых detach-процессов ОС
    /// освобождает асинхронно, одиночный Directory.Delete может успеть до
    /// освобождения (IOException «файл используется»). Сбой после всех
    /// попыток бросается наружу: индекс не тронут, повтор безопасен.
    /// </summary>
    private static void DeleteDirectoryIfExists(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (IOException) when (attempt < DeleteAttempts)
            {
                Thread.Sleep(DeleteAttemptDelayMs);
            }
        }
    }
}
