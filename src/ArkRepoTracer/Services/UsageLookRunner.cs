using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>
/// Takes the look at plan and usage that goes with a trace, on its own and at once, not behind the queue of traces.
/// The access lent for it is held for the seconds the look takes, not for the trace's wait and clone, and it is the
/// runner's own copy: the runner wipes it when the look ends, whatever happens, and nothing else can wipe it from
/// under the look (see <see cref="RepoCredential.Copy"/>).
/// <para>
/// A look never fails a trace. What the trace's watchers see of it (the phase) is a neutral sentence with no figures:
/// anyone sent to watch the same public trace sees that page too. The figures are kept in <see cref="UsageLooks"/>,
/// for the browser that asked.
/// </para>
/// </summary>
public sealed class UsageLookRunner
{
    /// <summary>The longest one look may take, waiting for its turn included.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    /// <summary>Looks taken at the same time. Every call waits its turn at api.github.com anyway; this keeps the line short.</summary>
    private const int Lanes = 4;

    // The phase's words. Anyone watching the trace may see them, so they say nothing about the account.
    public const string Reading = "Reading plan and usage for the browser that asked…";
    public const string Read = "Read for the browser that asked. Never part of the report.";
    public const string NotRead = "Not read this time. The report page can read them again.";
    public const string NotOffered = "Not read: plan and usage are read for GitHub.com repositories.";

    private readonly PlanUsageService _usage;
    private readonly UsageLooks _looks;
    private readonly ILogger<UsageLookRunner> _log;
    private readonly CancellationToken _stopping;
    private readonly SemaphoreSlim _lanes = new(Lanes);

    public UsageLookRunner(PlanUsageService usage, UsageLooks looks, IHostApplicationLifetime life, ILogger<UsageLookRunner> log)
    {
        _usage = usage;
        _looks = looks;
        _stopping = life.ApplicationStopping;
        _log = log;
    }

    /// <summary>
    /// Starts a look beside a queued trace and returns at once. The trace waits for it, a little, before it calls its
    /// report ready (<see cref="TraceJob.Look"/>).
    /// </summary>
    /// <param name="credential">The runner's own copy, or null to read only what GitHub shows anyone. Wiped when the look ends.</param>
    public Task<UsageSnapshot?> Start(RepoRef repo, RepoCredential? credential, string access, string ownerKey, TraceJob job)
    {
        job.Begin("usage", Reading);
        return Task.Run(() => RunAsync(repo, credential, access, ownerKey, job, CancellationToken.None));
    }

    /// <summary>One look, start to end. The credential is wiped before this returns.</summary>
    public async Task<UsageSnapshot?> RunAsync(RepoRef repo, RepoCredential? credential, string access, string ownerKey, TraceJob? job, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
            limit.CancelAfter(Limit);
            await _lanes.WaitAsync(limit.Token);
            try
            {
                var outcome = await _usage.LookAsync(repo, credential, access, limit.Token, ownerKey);
                if (outcome is { Status: "ready", Snapshot: { } look })
                {
                    _looks.Put(look);
                    if (job is not null)
                    {
                        job.LookId = look.Id;
                        job.End("usage", Read);
                    }
                    return look;
                }
                job?.End("usage", NotRead);
                return null;
            }
            finally
            {
                _lanes.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            job?.End("usage", NotRead);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The type only: a message can carry an address with the owner's name or a package's in it.
            _log.LogWarning("A look at plan and usage failed: {Error}", ex.GetType().Name);
            job?.End("usage", NotRead);
            return null;
        }
        finally
        {
            credential?.Wipe();
        }
    }
}
