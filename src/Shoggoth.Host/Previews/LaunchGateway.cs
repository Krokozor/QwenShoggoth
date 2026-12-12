using Shoggoth.Core.Security;

namespace Shoggoth.Host.Previews;

/// <summary>One FIFO across projects. A job owns its slot through exit, or through readiness in SerialBuilds.</summary>
public sealed class LaunchGateway(LaunchOptions options, string root) : IHostedService
{
    private sealed class Job(LaunchKey key, LaunchRecipe recipe, Func<CancellationToken, Task<string>> directory)
    {
        public LaunchKey Key => key;
        public LaunchRecipe Recipe => recipe;
        public Func<CancellationToken, Task<string>> Directory => directory;
        public CancellationTokenSource Stop { get; } = new();
        public LaunchState State { get; set; } = new(LaunchPhase.Queued, "В очереди");
        public Task? Running { get; set; }
        public bool HoldsSlot { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<LaunchKey, Job> _jobs = [];
    private readonly Queue<Job> _waiting = [];
    private bool _shutdown;
    private LaunchMode _mode = options.Mode;
    private int _occupied;

    public LaunchRecipe? Recipe(string project) => options.Projects.GetValueOrDefault(project);
    public LaunchMode Mode { get { lock (_gate) return _mode; } }
    public int Parallelism => options.Parallelism;

    public void SetMode(LaunchMode mode)
    {
        lock (_gate)
        {
            if (_jobs.Values.Any(job => job.State.Active))
                throw new InvalidOperationException("Сначала завершите активные запуски.");
            _mode = mode;
        }
    }

    public LaunchState? Get(LaunchKey key)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(key, out var job)) return null;
            if (job.State.Phase != LaunchPhase.Queued) return job.State;
            var ahead = _waiting.TakeWhile(next => next != job).Count(next => next.State.Active);
            return job.State with { Detail = $"Место в очереди — {ahead + 1}" };
        }
    }

    public void Enqueue(LaunchKey key, LaunchRecipe recipe, Func<CancellationToken, Task<string>> directory)
    {
        lock (_gate)
        {
            if (_shutdown) throw new InvalidOperationException("Хост останавливается.");
            if (_jobs.TryGetValue(key, out var previous) && previous.State.Active)
                throw new InvalidOperationException("Эта рабочая копия уже запущена или ожидает.");
            var job = new Job(key, recipe, directory);
            _jobs[key] = job;
            _waiting.Enqueue(job);
            Dispatch();
        }
    }

    public void CancelObsolete(string project, Func<LaunchKey, bool> obsolete)
    {
        LaunchKey[] keys;
        lock (_gate) keys = _jobs.Keys.Where(k => k.Project == project).ToArray();
        foreach (var key in keys)
            if (obsolete(key)) Cancel(key);
    }

    public void Cancel(LaunchKey key)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(key, out var job) || !job.State.Active) return;
            if (job.State.Recovered && !_shutdown) return;
            if (job.Running == null)
            {
                job.State = new(LaunchPhase.Stopped, "Снято с очереди");
                job.Stop.Dispose();
                return;
            }
            job.State = new(LaunchPhase.Stopping, "Остановка");
            _ = job.Stop.CancelAsync();
        }
    }

    // Only called while holding _gate. No process or Git operations run under this lock.
    private void Dispatch()
    {
        var limit = _mode == LaunchMode.Parallel ? options.Parallelism : 1;
        while (!_shutdown && _occupied < limit && _waiting.TryDequeue(out var job))
        {
            if (!job.State.Active) continue;
            job.State = new(LaunchPhase.Starting, "Проверка рабочей копии и запуск");
            job.HoldsSlot = true;
            _occupied++;
            job.Running = Task.Run(() => ExecuteAsync(job));
        }
    }

    private void Release(Job job)
    {
        if (!job.HoldsSlot) return;
        job.HoldsSlot = false;
        _occupied--;
        Dispatch();
    }

    private async Task ExecuteAsync(Job job, PreviewProcess.Lease? recovered = null)
    {
        LaunchState final;
        var token = job.Stop.Token;
        try
        {
            void Ready(string url)
            {
                lock (_gate)
                {
                    if (token.IsCancellationRequested) return;
                    job.State = new(LaunchPhase.Ready, "Готово", url, recovered != null);
                    if (_mode == LaunchMode.SerialBuilds) Release(job);
                }
            }

            var runner = new PreviewProcess(root, options.PreferredPort);
            if (recovered != null)
                await runner.ObserveAsync(recovered, Ready, token);
            else
            {
                var dir = await job.Directory(token);
                token.ThrowIfCancellationRequested();
                await runner.RunAsync(job.Key, job.Recipe, dir, Ready, token);
            }
            final = new(LaunchPhase.Stopped, "Завершено");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            final = new(LaunchPhase.Stopped, "Остановлено");
        }
        catch (Exception ex)
        {
            final = new(LaunchPhase.Failed, SecretRedactor.Redact(ex.Message));
        }
        lock (_gate)
        {
            job.State = final;
            job.Stop.Dispose();
            Release(job);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var lease in PreviewProcess.Restore(root))
        {
            lock (_gate)
            {
                var job = new Job(lease.Key, new(), _ => Task.FromResult(""))
                {
                    HoldsSlot = true,
                    State = new(LaunchPhase.Starting, "Проверка процесса после рестарта", Recovered: true)
                };
                _occupied++;
                _jobs[lease.Key] = job;
                job.Running = Task.Run(() => ExecuteAsync(job, lease));
            }
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task[] running;
        lock (_gate)
        {
            _shutdown = true;
            foreach (var key in _jobs.Keys) Cancel(key);
            running = _jobs.Values.Select(j => j.Running).OfType<Task>().ToArray();
        }
        await Task.WhenAll(running).WaitAsync(cancellationToken);
    }
}
