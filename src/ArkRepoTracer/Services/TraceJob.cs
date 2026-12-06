using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

public enum TraceState { Queued, Running, Done, Failed, Cancelled }

public sealed class TracePhase(string key, string label)
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    /// <summary>pending | running | done | skipped</summary>
    public string State { get; set; } = "pending";
    public string Detail { get; set; } = "";
    public int Done { get; set; }
    public int Total { get; set; }
}

/// <summary>One trace from the moment access is settled to the moment the report is stored and the clone is gone.</summary>
public sealed class TraceJob
{
    /// <summary>What the trace is watched under. Anyone sent to wait for the same trace is given it.</summary>
    public string Id { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Held only by the visitor who started the trace (in a cookie): it is what lets them cancel it, and later delete its report.</summary>
    public string OwnerKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Where the finished report was filed: <c>github/owner/repo/report/20261205-143015-12345</c>.</summary>
    public string? ReportFolder { get; set; }

    /// <summary>The finished report in brief: its grade and score, for the host's own record.</summary>
    public ReportCard? Report { get; set; }

    /// <summary>
    /// The key the <see cref="TraceRegistry"/> keeps for this repository. A repository that needed a credential
    /// is filed under it, so every trace of it lands at one address and its badge never moves. Without one
    /// (the record could not be read), the trace's own id is used instead.
    /// </summary>
    public string? RepoId { get; init; }

    public required RepoRef Repo { get; init; }
    public required AccessProbe Probe { get; init; }

    /// <summary>
    /// The credential git clones with: the one lent, for a repository that needed it, and none for a public one.
    /// Wiped as soon as the clone and the provider calls are done.
    /// </summary>
    public RepoCredential? Credential { get; init; }

    /// <summary>
    /// The look at plan and usage taken beside this trace, for the browser that started it, with its own copy of the
    /// access (see <see cref="UsageLookRunner"/>). Null when there is none to take: plan and usage reads GitHub.com
    /// repositories only. The trace never holds that access itself.
    /// </summary>
    public Task<UsageSnapshot?>? Look { get; set; }

    /// <summary>The look, once taken. It is kept in this host's memory (UsageLooks), never with the report.</summary>
    public string? LookId { get; set; }

    /// <summary>public | token | embedded | device</summary>
    public string AccessMode { get; init; } = "public";

    public string ClientKey { get; init; } = "";
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public TraceState State { get; set; } = TraceState.Queued;
    public string? Error { get; set; }
    public CancellationTokenSource Cancellation { get; } = new();
    public List<LedgerEvent> Ledger { get; } = [];

    public TracePhase[] Phases { get; } =
    [
        new("usage", "Reading plan and usage on GitHub, beside the trace"),
        new("clone", "Borrowing a copy of the repository"),
        new("history", "Walking every commit, first to last"),
        new("patches", "Reading every line ever added or removed"),
        new("head", "Surveying the code as it stands today"),
        new("score", "Weighing it all up"),
        new("wipe", "Wiping the borrowed copy and the access"),
    ];

    public TracePhase Phase(string key) => Phases.First(p => p.Key == key);

    public void Begin(string key, string detail = "")
    {
        var p = Phase(key);
        p.State = "running";
        p.Detail = detail;
    }

    public void Progress(string key, int done, int total, string detail)
    {
        var p = Phase(key);
        p.Done = done;
        p.Total = total;
        p.Detail = detail;
    }

    public void Skip(string key, string detail)
    {
        var p = Phase(key);
        p.State = "skipped";
        p.Detail = detail;
    }

    public void End(string key, string detail)
    {
        var p = Phase(key);
        p.State = "done";
        p.Detail = detail;
        if (p.Total > 0) p.Done = p.Total;
    }

    public void Log(string text)
    {
        lock (Ledger) Ledger.Add(new LedgerEvent(DateTimeOffset.UtcNow, text));
    }
}

/// <summary>Holds the running and recent traces, and the queue the workers drain.</summary>
public sealed class TraceCoordinator
{
    private readonly ConcurrentDictionary<string, TraceJob> _jobs = new();
    private readonly Channel<TraceJob> _queue;
    private readonly TracerOptions _options;

    public TraceCoordinator(IOptions<TracerOptions> options)
    {
        _options = options.Value;
        _queue = Channel.CreateBounded<TraceJob>(Math.Max(1, _options.MaxQueuedTraces));
    }

    public ChannelReader<TraceJob> Reader => _queue.Reader;

    public bool TryEnqueue(TraceJob job)
    {
        Forget();
        if (!_queue.Writer.TryWrite(job)) return false;
        _jobs[job.Id] = job;
        return true;
    }

    public TraceJob? Get(string id) => _jobs.GetValueOrDefault(id);

    public int QueuePosition(TraceJob job) =>
        _jobs.Values.Count(j => j.State == TraceState.Queued && j.CreatedAt < job.CreatedAt);

    /// <summary>
    /// A trace of the same public repository that is already queued or under way, whoever started it. A second
    /// visitor watches that one: a repository is never cloned twice at the same time.
    /// </summary>
    public TraceJob? FindActive(RepoRef repo) =>
        _jobs.Values.FirstOrDefault(j => j.State is TraceState.Queued or TraceState.Running && j.AccessMode == "public" &&
                                         j.Repo.CloneUrl == repo.CloneUrl);

    /// <summary>Traces this client started in the last hour (the hourly budget).</summary>
    public bool OverBudget(string clientKey)
    {
        var since = DateTimeOffset.UtcNow.AddHours(-1);
        return _jobs.Values.Count(j => j.ClientKey == clientKey && j.CreatedAt > since) >= Math.Max(1, _options.TracesPerHourPerClient);
    }

    private void Forget()
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var (id, job) in _jobs)
            if (job.FinishedAt is { } done && done < cutoff) _jobs.TryRemove(id, out _);
    }
}

/// <summary>Drains the queue with a fixed number of traces in flight.</summary>
public sealed class TraceWorker : BackgroundService
{
    private readonly TraceCoordinator _coordinator;
    private readonly TraceEngine _engine;
    private readonly WorkspaceManager _workspace;
    private readonly ReportStore _store;
    private readonly TraceRegistry _registry;
    private readonly TracerOptions _options;
    private readonly ILogger<TraceWorker> _log;

    public TraceWorker(TraceCoordinator coordinator, TraceEngine engine, WorkspaceManager workspace, ReportStore store, TraceRegistry registry,
        IOptions<TracerOptions> options, ILogger<TraceWorker> log)
    {
        _coordinator = coordinator;
        _engine = engine;
        _workspace = workspace;
        _store = store;
        _registry = registry;
        _options = options.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var purged = _workspace.PurgeLeftovers();
        if (purged > 0) _log.LogInformation("Removed {Count} clone(s) left behind by an earlier run", purged);
        _store.PurgeExpired();
        // Opened before the first trace is taken up, so that traces cut short by the last stop are marked as such.
        if (await _registry.ReadyAsync()) _log.LogInformation("Trace requests are recorded in {File}", _registry.DatabaseFile);

        var lanes = Enumerable.Range(0, Math.Clamp(_options.MaxConcurrentTraces, 1, 16)).Select(_ => Lane(stoppingToken));
        await Task.WhenAll(lanes.Append(Housekeeping(stoppingToken)));
    }

    /// <summary>
    /// A host that stays up for months still has to let old reports go. And a clone whose deletion failed when its
    /// trace ended (a file still held open, say) is not left for the next restart: it is tried again here, every minute.
    /// </summary>
    private async Task Housekeeping(CancellationToken stopping)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(stopping))
            {
                var swept = _workspace.PurgeLeftovers();
                if (swept > 0) _log.LogInformation("Removed {Count} clone(s) whose deletion had been deferred", swept);
                var removed = _store.PurgeExpired();
                if (removed > 0) _log.LogInformation("Removed {Count} report(s) past their retention", removed);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task Lane(CancellationToken stopping)
    {
        try
        {
            await foreach (var job in _coordinator.Reader.ReadAllAsync(stopping))
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, job.Cancellation.Token);
                try
                {
                    await _engine.RunAsync(job, linked.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    // The engine reports its own failures; this is the net under it, so one bad trace cannot stop the lane.
                    _log.LogError(ex, "Trace {Id} ended outside the engine's own handling", job.Id);
                    job.State = TraceState.Failed;
                    job.Error ??= "The trace failed unexpectedly. Nothing was kept.";
                    job.FinishedAt ??= DateTimeOffset.UtcNow;
                }
                await _registry.FinishAsync(job);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }
}
