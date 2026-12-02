using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace JobHunting.Server;

/// <summary>What a piece of AI work does. Process moves a job on through extract, match, tailor and review.</summary>
public enum AiTaskKind { Process, Salary, Company, RecruiterTest, Chat }

public enum AiTaskState { Waiting, Running }

/// <summary>One task in the queue, as the dashboard shows it.</summary>
public sealed record QueueItem(
    string Id,
    string JobId,
    AiTaskKind Kind,
    AiTaskState State,
    /// <summary>Run now, or a question: it runs whatever the pause and the parallel limit.</summary>
    bool Forced,
    /// <summary>The model call under way (extract, match, tailor, revise, review, salary, company, recruiterTest, chat).</summary>
    string? Step,
    string? Model,
    string? Effort,
    DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? StepStartedAt);

/// <summary>The engine's queue: the running tasks, then the waiting ones in the order they'll start.</summary>
public sealed record QueueState(bool Paused, int MaxParallel, IReadOnlyList<QueueItem> Items);

public sealed record MaxParallelBody(int MaxParallel);

public sealed record MoveBody(int Index);

/// <summary>A task's handle on the engine: its job, its stop signal, and the one way it may call a model.</summary>
public sealed class AiTaskContext
{
    private readonly AiEngine _engine;
    private readonly QueuedTask _task;

    internal AiTaskContext(AiEngine engine, QueuedTask task)
    {
        _engine = engine;
        _task = task;
    }

    public string JobId => _task.JobId;

    /// <summary>Cancelled when the task is removed from the queue, or the server shuts down.</summary>
    public CancellationToken Token => _task.Stop!.Token;

    /// <summary>One model call, named by its step ("extract", "salary", …) in the queue and in the job's run log.</summary>
    public Task<ModelResult> CallAsync(string step, string promptFile, string input, ClaudeStepOptions options, Func<ModelEvent, Task>? onEvent = null) =>
        _engine.CallAsync(_task, step, promptFile, input, options, onEvent);
}

internal sealed class QueuedTask(string id, string jobId, AiTaskKind kind)
{
    public string Id { get; } = id;
    public string JobId { get; } = jobId;
    public AiTaskKind Kind { get; } = kind;
    public bool Forced { get; set; }
    public string? Step { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public DateTimeOffset QueuedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? StepStartedAt { get; set; }

    /// <summary>Set once the task starts.</summary>
    public CancellationTokenSource? Stop { get; set; }

    public QueueItem ToItem(AiTaskState state) =>
        new(Id, JobId, Kind, state, Forced, Step, Model, Effort, QueuedAt, StartedAt, StepStartedAt);
}

/// <summary>
/// Runs all AI work: processing jobs, salary estimates, company research, recruiter tests and questions. They share one queue, so the
/// dashboard's queue is exactly this class's state, and every model call goes through <see cref="CallAsync"/>, which
/// sends it to the step's provider and logs its cost on the job.
/// Up to MaxParallel queued tasks run at once, in queue order, unless the queue is paused. Run now and questions start
/// at once, past the pause and the limit. A job never runs two tasks of the same kind at the same time.
/// </summary>
public sealed class AiEngine(
    JobStore store,
    JobEvents events,
    JobPipeline pipeline,
    JobResearch research,
    RecruiterTester recruiterTester,
    IEnumerable<IModelBackend> backends,
    Paths paths,
    IOptions<JobHuntingOptions> options,
    ILogger<AiEngine> logger) : BackgroundService
{
    public const int MaxParallelLimit = 16;

    private readonly Lock _gate = new();
    private readonly List<QueuedTask> _waiting = [];
    private readonly List<QueuedTask> _running = [];
    private readonly string _settingsFile = Path.Combine(paths.RepoRoot, "data", "queue.json");
    private int _maxParallel = Math.Clamp(options.Value.Workers, 1, MaxParallelLimit);
    private bool _paused;
    private bool _started;
    private CancellationToken _shutdown;

    public QueueState State
    {
        get { lock (_gate) return Snapshot(); }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _shutdown = ct;
        try
        {
            if (Files.ReadIfExists(_settingsFile) is { } text && JsonNode.Parse(text) is JsonObject saved)
            {
                if (saved["maxParallel"]?.GetValue<int>() is { } max) _maxParallel = Math.Clamp(max, 1, MaxParallelLimit);
                if (saved["paused"]?.GetValue<bool>() is { } paused) _paused = paused;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            logger.LogWarning(ex, "Ignoring unreadable {File}", _settingsFile);
        }

        // Work that was waiting or running when the server stopped is queued again. Nothing else starts by itself:
        // new, ready-to-tailor, finished, failed and held jobs wait for you.
        foreach (var job in store.List()
                     .Where(j => j.Status is ProcessingStatus.Queued or ProcessingStatus.Extracting or ProcessingStatus.Scoring
                         or ProcessingStatus.Tailoring or ProcessingStatus.Rendering or ProcessingStatus.Reviewing)
                     .OrderBy(j => j.CapturedAt))
        {
            if (job.Status != ProcessingStatus.Queued) store.Update(job.Id, s => s.Status = ProcessingStatus.Queued);
            Enqueue(job.Id, AiTaskKind.Process);
        }
        foreach (var job in store.List())
        {
            if (job.SalaryResearch?.State is ResearchState.Queued or ResearchState.Running) Enqueue(job.Id, AiTaskKind.Salary);
            if (job.CompanyResearch?.State is ResearchState.Queued or ResearchState.Running) Enqueue(job.Id, AiTaskKind.Company);
            if (job.RecruiterTestStatus?.State is ResearchState.Queued or ResearchState.Running) Enqueue(job.Id, AiTaskKind.RecruiterTest);
        }

        logger.LogInformation("AI engine started: up to {Max} at a time, providers: {Providers}",
            _maxParallel, string.Join(", ", backends.Select(b => b.Name)));
        lock (_gate)
        {
            _started = true;
            Changed();
        }
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            // shutting down: running tasks are cancelled with it, and queued again on next start
        }
    }

    /// <summary>
    /// Adds a task at the back of the queue. False when one of that kind is already waiting for the job, or, for anything
    /// but processing, running. A job being processed may wait again: a change request that arrives
    /// mid-run is picked up once the run ends.
    /// </summary>
    public bool Enqueue(string jobId, AiTaskKind kind)
    {
        if (kind == AiTaskKind.Chat) throw new ArgumentException("Questions run through RunInteractiveAsync.", nameof(kind));
        lock (_gate)
            if (IsQueued(jobId, kind)) return false;
        // Before it's visible to the dispatcher, so this can't overwrite "running".
        if (IsResearch(kind))
            store.Update(jobId, s =>
            {
                if (ResearchOf(s, kind)?.State != ResearchState.Running) SetResearch(s, kind, new ResearchStatus(ResearchState.Queued));
            });
        lock (_gate)
        {
            if (IsQueued(jobId, kind)) return false;
            _waiting.Add(new QueuedTask(RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 8), jobId, kind));
            Changed();
            return true;
        }
    }

    /// <summary>
    /// Takes a waiting task out of the queue, or stops a running one. A job taken out or stopped goes on hold and keeps
    /// everything done so far; research taken out or stopped is simply dropped. False when there's no such task.
    /// </summary>
    public bool Remove(string taskId)
    {
        QueuedTask? removed;
        bool processRunning;
        lock (_gate)
        {
            if (_running.FirstOrDefault(t => t.Id == taskId) is { } running)
            {
                running.Stop?.Cancel(); // the task ends with OperationCanceledException; see RunAsync
                return true;
            }
            removed = _waiting.FirstOrDefault(t => t.Id == taskId);
            if (removed is null) return false;
            _waiting.Remove(removed);
            processRunning = _running.Any(t => t.JobId == removed.JobId && t.Kind == AiTaskKind.Process);
            Changed();
        }
        if (removed.Kind == AiTaskKind.Process && !processRunning)
            store.Update(removed.JobId, s =>
            {
                s.Status = ProcessingStatus.OnHold;
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "held"));
            });
        else if (IsResearch(removed.Kind))
            store.Update(removed.JobId, s => SetResearch(s, removed.Kind, null));
        return true;
    }

    /// <summary>Moves a waiting task to a place among the waiting ones: 0 is next.</summary>
    public bool Move(string taskId, int index) => Change(() =>
    {
        if (_waiting.FirstOrDefault(t => t.Id == taskId) is not { } task) return false;
        _waiting.Remove(task);
        _waiting.Insert(Math.Clamp(index, 0, _waiting.Count), task);
        return true;
    });

    /// <summary>
    /// Starts a waiting task now, whatever the pause and the parallel limit. If the job's same kind of work is still
    /// running, it starts the moment that ends.
    /// </summary>
    public bool RunNow(string taskId) => Change(() =>
    {
        if (_waiting.FirstOrDefault(t => t.Id == taskId) is not { } task) return false;
        task.Forced = true;
        return true;
    });

    /// <summary>Paused: running tasks finish, and nothing new starts except Run now and questions. Kept across restarts.</summary>
    public void SetPaused(bool paused)
    {
        if (Change(() =>
            {
                if (_paused == paused) return false;
                _paused = paused;
                return true;
            }))
            SaveSettings();
    }

    /// <summary>How many queued tasks run at once. Lowering it stops nothing: the excess finishes first. Kept across restarts.</summary>
    public void SetMaxParallel(int max)
    {
        max = Math.Clamp(max, 1, MaxParallelLimit);
        if (Change(() =>
            {
                if (_maxParallel == max) return false;
                _maxParallel = max;
                return true;
            }))
            SaveSettings();
    }

    private void SaveSettings()
    {
        JsonObject settings;
        lock (_gate) settings = new JsonObject { ["maxParallel"] = _maxParallel, ["paused"] = _paused };
        Files.WriteAtomic(_settingsFile, settings.ToJsonString(Json.Files) + "\n");
    }

    /// <summary>Takes the job's waiting task of that kind out of the queue, leaving the job as it is.</summary>
    public bool Dequeue(string jobId, AiTaskKind kind) => Change(() => _waiting.RemoveAll(t => t.JobId == jobId && t.Kind == kind) > 0);

    /// <summary>For a job being deleted: drops its waiting tasks and stops its running ones.</summary>
    public void Forget(string jobId) => Change(() =>
    {
        foreach (var t in _running.Where(t => t.JobId == jobId)) t.Stop?.Cancel();
        return _waiting.RemoveAll(t => t.JobId == jobId) > 0;
    });

    /// <summary>
    /// Runs a question at once: listed as running in the queue, stoppable from there, but never waiting and not
    /// counted against the limit. <paramref name="ct"/> is the asker's (closing the page stops it).
    /// </summary>
    public async Task<T> RunInteractiveAsync<T>(string jobId, AiTaskKind kind, Func<AiTaskContext, Task<T>> work, CancellationToken ct)
    {
        var task = new QueuedTask(RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 8), jobId, kind)
        {
            Forced = true,
            StartedAt = DateTimeOffset.Now,
            Stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown),
        };
        lock (_gate)
        {
            _running.Add(task);
            Changed();
        }
        try
        {
            return await work(new AiTaskContext(this, task));
        }
        finally
        {
            Finish(task);
        }
    }

    /// <summary>Every model call: shown on the task in the queue, sent to the step's provider, and logged on the job.</summary>
    internal async Task<ModelResult> CallAsync(
        QueuedTask task, string step, string promptFile, string input, ClaudeStepOptions options, Func<ModelEvent, Task>? onEvent)
    {
        var backend = backends.FirstOrDefault(b => string.Equals(b.Name, options.Provider, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"No model provider named '{options.Provider}'. Known: {string.Join(", ", backends.Select(b => b.Name))}.");
        lock (_gate)
        {
            task.Step = step;
            task.Model = options.Model;
            task.Effort = options.Effort;
            task.StepStartedAt = DateTimeOffset.Now;
            Changed();
        }
        var result = await backend.RunAsync(promptFile, input, options, onEvent, task.Stop!.Token);
        store.RecordRun(task.JobId, step, options, result);
        return result;
    }

    private async Task RunAsync(QueuedTask task)
    {
        var context = new AiTaskContext(this, task);
        var started = DateTimeOffset.Now;
        logger.LogInformation("Job {Id}: {Kind} started{Forced}", task.JobId, task.Kind, task.Forced ? " (run now)" : "");
        try
        {
            switch (task.Kind)
            {
                case AiTaskKind.Process:
                    await pipeline.RunAsync(context); // records its own failures on the job
                    break;
                case AiTaskKind.Salary:
                case AiTaskKind.Company:
                case AiTaskKind.RecruiterTest:
                    store.Update(task.JobId, s => SetResearch(s, task.Kind, new ResearchStatus(ResearchState.Running)));
                    // On success the step clears the status itself, in the update that saves its result.
                    if (task.Kind == AiTaskKind.Salary) await research.EstimateSalaryAsync(context);
                    else if (task.Kind == AiTaskKind.Company) await research.ResearchCompanyAsync(context);
                    else await recruiterTester.RunAsync(context);
                    break;
            }
            logger.LogInformation("Job {Id}: {Kind} finished in {Seconds:0}s", task.JobId, task.Kind, (DateTimeOffset.Now - started).TotalSeconds);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // shutting down; queued again on next start
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Job {Id}: {Kind} stopped from the queue after {Seconds:0}s", task.JobId, task.Kind, (DateTimeOffset.Now - started).TotalSeconds);
            if (task.Kind == AiTaskKind.Process)
                store.Update(task.JobId, s =>
                {
                    s.Status = ProcessingStatus.OnHold;
                    s.Error = null;
                    s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "stopped"));
                });
            else
                store.Update(task.JobId, s => SetResearch(s, task.Kind, null));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {Id}: {Kind} failed", task.JobId, task.Kind);
            if (IsResearch(task.Kind))
                store.Update(task.JobId, s => SetResearch(s, task.Kind, new ResearchStatus(ResearchState.Failed, ex.Message)));
        }
        finally
        {
            Finish(task);
        }
    }

    private void Finish(QueuedTask task)
    {
        lock (_gate)
        {
            _running.Remove(task);
            task.Stop?.Dispose();
            Changed();
        }
    }

    /// <summary>Starts what may start: Run now tasks whatever the pause and limit, then queue order up to the limit. Call inside the lock.</summary>
    private void Dispatch()
    {
        foreach (var task in _waiting.Where(t => t.Forced && !IsBlocked(t)).ToList()) Start(task);
        while (!_paused && _running.Count(t => !t.Forced) < _maxParallel && _waiting.FirstOrDefault(t => !IsBlocked(t)) is { } next)
            Start(next);
    }

    private void Start(QueuedTask task)
    {
        _waiting.Remove(task);
        task.StartedAt = DateTimeOffset.Now;
        task.Stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
        _running.Add(task);
        _ = Task.Run(() => RunAsync(task), CancellationToken.None);
    }

    /// <summary>The job's same kind of work is running; this waits until it ends.</summary>
    private bool IsBlocked(QueuedTask task) => _running.Any(r => r.JobId == task.JobId && r.Kind == task.Kind);

    private bool IsQueued(string jobId, AiTaskKind kind) =>
        _waiting.Any(t => t.JobId == jobId && t.Kind == kind)
        || (kind != AiTaskKind.Process && _running.Any(t => t.JobId == jobId && t.Kind == kind));

    private bool Change(Func<bool> mutate)
    {
        lock (_gate)
        {
            if (!mutate()) return false;
            Changed();
            return true;
        }
    }

    /// <summary>Starts whatever may start now, and tells the dashboard. Call inside the lock.</summary>
    private void Changed()
    {
        if (_started) Dispatch();
        events.PublishQueue(Snapshot());
    }

    private QueueState Snapshot() => new(
        _paused,
        _maxParallel,
        [.. _running.OrderBy(t => t.StartedAt).Select(t => t.ToItem(AiTaskState.Running)), .. _waiting.Select(t => t.ToItem(AiTaskState.Waiting))]);

    /// <summary>Work with its own status on the job, rather than moving the job itself on.</summary>
    private static bool IsResearch(AiTaskKind kind) => kind is AiTaskKind.Salary or AiTaskKind.Company or AiTaskKind.RecruiterTest;

    private static ResearchStatus? ResearchOf(JobState s, AiTaskKind kind) => kind switch
    {
        AiTaskKind.Salary => s.SalaryResearch,
        AiTaskKind.Company => s.CompanyResearch,
        _ => s.RecruiterTestStatus,
    };

    private static void SetResearch(JobState s, AiTaskKind kind, ResearchStatus? status)
    {
        if (kind == AiTaskKind.Salary) s.SalaryResearch = status;
        else if (kind == AiTaskKind.Company) s.CompanyResearch = status;
        else s.RecruiterTestStatus = status;
    }
}
