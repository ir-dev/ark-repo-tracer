using System.Diagnostics;
using System.Reflection;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>
/// Runs one trace: borrow a bare copy, read it three ways, build the report, and leave nothing behind.
/// The lent credential is wiped as soon as the copy is made; the copy is deleted before the report is stored,
/// so the report's own access ledger can truthfully say that both are gone.
/// <para>
/// What a trace asks of the repository's host does not grow with the history: one clone (a single download,
/// never repeated when it fails) and one API call for the recent CI runs. Every commit, diff and file is then
/// read from the local copy.
/// </para>
/// <para>
/// For a GitHub.com repository a look at plan and usage is taken beside the trace, by <see cref="UsageLookRunner"/>
/// with its own copy of the access; the trace holds none of it. Before it calls the report ready the trace waits a
/// little for that look, and then keeps it for the browser that asked for a while longer. Nothing of the look reaches
/// the report or the ARK score.
/// </para>
/// </summary>
public sealed class TraceEngine
{
    private readonly GitRunner _git;
    private readonly WorkspaceManager _workspace;
    private readonly ProviderClient _provider;
    private readonly ReportStore _store;
    private readonly HostGate _gate;
    private readonly UsageLooks _looks;
    private readonly TracerOptions _options;
    private readonly ILogger<TraceEngine> _log;

    /// <summary>How long a finished trace waits for the look beside it before it calls the report ready.</summary>
    private static readonly TimeSpan LookWait = TimeSpan.FromSeconds(60);

    public static string Version { get; } =
        typeof(TraceEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    public TraceEngine(GitRunner git, WorkspaceManager workspace, ProviderClient provider, ReportStore store, HostGate gate,
        UsageLooks looks, IOptions<TracerOptions> options, ILogger<TraceEngine> log)
    {
        _git = git;
        _workspace = workspace;
        _provider = provider;
        _store = store;
        _gate = gate;
        _looks = looks;
        _options = options.Value;
        _log = log;
    }

    public async Task RunAsync(TraceJob job, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        job.State = TraceState.Running;
        job.StartedAt = DateTimeOffset.UtcNow;
        var dir = _workspace.Create(job.Id);
        var repoDir = Path.Combine(dir, "repo.git");
        TraceReport? report = null;
        var hadCredential = job.Credential is not null;
        if (job.Look is null) job.Skip("usage", UsageLookRunner.NotOffered);

        try
        {
            // 1. Borrow a copy.
            job.Begin("clone", "Connecting…");
            job.Log(hadCredential
                ? "Clone started with the lent credential (sent to " + job.Repo.Host + " only, never written to disk)."
                : "Clone started without any credential.");
            await CloneAsync(job, repoDir, ct);
            var cloneBytes = WorkspaceManager.DirectorySize(repoDir);
            job.End("clone", $"{Fmt.Bytes(cloneBytes)} received");
            job.Log($"Clone finished: {Fmt.Bytes(cloneBytes)}, every branch and tag.");

            // The provider is asked about CI while the credential still exists; after this it is gone. A public
            // repository's runs are read the same way whoever traces it: git was given nothing, and nor is this call.
            // A private repository's runs can be asked for only with the access lent, and whether they are answered
            // depends on that access's scopes: they are shown in the report, and "CI success" is not scored for them,
            // so two visitors lending different access get the same score.
            var ci = await _provider.GetCiRunsAsync(job.Repo, job.Credential, ct);
            if (hadCredential || job.AccessMode != "public") (ci ??= new CiSignals()).LentAccess = true;
            var lent = job.Credential is { IsWiped: false };
            job.Credential?.Wipe();
            if (lent) job.Log("Credential discarded from memory. The rest of the trace reads the local copy only.");

            // 2. Every commit.
            job.Begin("history", "Listing commits…");
            var history = await new HistoryReader(_git).ReadAsync(repoDir,
                (done, total) => job.Progress("history", done, total, $"{done:N0} of {total:N0} commits"), ct);
            job.End("history", $"{history.Commits.Count:N0} commits by {history.People.Count:N0} people, {history.Branches.Count:N0} branches, {history.Tags.Count:N0} tags");

            // 3. Every diff.
            job.Begin("patches", "Opening the first diff…");
            var patches = await new PatchScanner(_git).ScanAsync(repoDir, history.Commits.Count, TimeSpan.FromMinutes(_options.PatchScanMinutes),
                (done, total) => job.Progress("patches", done, total, $"{done:N0} of {total:N0} commits"), ct);
            job.End("patches", $"{patches.LinesScanned:N0} added lines read" + (patches.Partial ? " (stopped at the time budget)" : ""));

            // 4. HEAD.
            job.Begin("head", "Listing files…");
            var head = await new HeadSnapshotReader(_git).ReadAsync(repoDir, patches.Secrets.Select(s => s.Value).ToList(), _options.MaxLineCountFileKb,
                (done, total) => job.Progress("head", done, total, $"{done:N0} of {total:N0} files"), ct);
            job.End("head", Fmt.Count(head.Files.Count, "file"));

            // 5. The report.
            job.Begin("score", "Scoring…");
            var inputs = new TraceInputs(job.Repo, job.Probe, history, patches, head, ci, DateTimeOffset.UtcNow);
            report = await Task.Run(() => new ReportBuilder(inputs).Build(), ct);
            // A repository anyone can read is filed under its name. One that needed a credential is filed under
            // a random key, so that neither its report nor its badge can be found by knowing what it is called.
            // The key is the repository's own, so its badge keeps one address from trace to trace.
            report.RepoKey = job.AccessMode == "public" ? ReportAddress.RepoKey(job.Repo)
                : ReportAddress.PrivateKey(ReportStore.IsValidId(job.RepoId) ? job.RepoId! : job.Id);
            report.Refs = job.Probe.Refs;
            report.EngineVersion = Version;
            report.GeneratedAt = DateTimeOffset.UtcNow;
            // The look beside the trace is nearly always done by now. A slow one is waited for a little, so the report
            // opens with it; one slower still lands when it lands, and the report page shows it on the next visit.
            if (job.Look is { IsCompleted: false } pending)
            {
                job.Progress("score", 0, 0, "Waiting a moment for plan and usage…");
                try { await pending.WaitAsync(LookWait, ct); }
                catch (TimeoutException) { }
            }
            job.End("score", $"Grade {report.Score.Grade} · {report.Score.Overall}/100");
        }
        catch (OperationCanceledException)
        {
            job.State = TraceState.Cancelled;
            job.Error = "The trace was cancelled.";
        }
        catch (TraceException ex)
        {
            job.State = TraceState.Failed;
            job.Error = ex.Message;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Trace {Id} failed", job.Id);
            job.State = TraceState.Failed;
            job.Error = "The trace failed unexpectedly. Nothing was kept.";
        }
        finally
        {
            // 6. Leave nothing behind, whatever happened above.
            job.Begin("wipe");
            job.Credential?.Wipe();
            var deleted = _workspace.Release(dir);
            job.Log(deleted
                ? "The borrowed copy was deleted from this host, and its folder was checked: nothing of it is left."
                : "The borrowed copy could not be deleted at once (a file was still held open). This host tries again every minute until it is gone.");
            job.End("wipe", deleted ? "Copy deleted and checked, access discarded" : "Deletion is being retried");
        }

        if (report is not null)
        {
            try
            {
                report.DurationSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1);
                report.Access = new AccessLedger
                {
                    Mode = job.AccessMode,
                    Summary = job.AccessMode switch
                    {
                        "public" => "A public repository: it was read without any credential.",
                        "device" => "You authorised this host on GitHub for one trace. The token stayed in memory, was used for the clone, and was discarded.",
                        "embedded" => "The link you pasted carried a credential. It was used for the clone only, kept in memory, and discarded.",
                        _ => "You lent a read token for one trace. It stayed in memory, was used for the clone, and was discarded.",
                    },
                    Events = [.. job.Ledger],
                };
                job.Report = await _store.SaveAsync(report, job.Id, job.OwnerKey);
                job.ReportFolder = job.Report.Folder;
                job.State = TraceState.Done;
                // The browser that started the trace finds its look beside the report for a while yet.
                _looks.Touch(job.LookId);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Trace {Id}: the report could not be stored", job.Id);
                job.State = TraceState.Failed;
                job.Error = "The report could not be stored.";
            }
        }
        job.FinishedAt = DateTimeOffset.UtcNow;
        foreach (var p in job.Phases.Where(p => p.State is "pending" or "running")) p.State = "skipped";
    }

    private async Task CloneAsync(TraceJob job, string repoDir, CancellationToken ct)
    {
        var auth = job.Credential is null ? null : new GitAuth(job.Repo.Host, job.Credential, job.Repo.Provider);
        var maxBytes = _options.MaxRepoSizeMb * 1024L * 1024L;
        var tooBig = false;

        if (_gate.Resting(job.Repo.Host) is { } resting) throw new TraceException(AccessProbeService.SlowDownMessage(job.Repo.Host, resting));
        if (_gate.CloneWouldWait(job.Repo.Host))
            job.Progress("clone", 0, 0, $"Waiting for another clone from {job.Repo.Host} to finish, so as not to load it twice over…");
        using var berth = await _gate.CloneAsync(job.Repo.Host, ct);

        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdog = Task.Run(async () =>
        {
            try
            {
                while (!guard.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), guard.Token);
                    var size = WorkspaceManager.DirectorySize(repoDir);
                    job.Progress("clone", 0, 0, $"{Fmt.Bytes(size)} received");
                    if (size > maxBytes) { tooBig = true; guard.Cancel(); }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        GitResult result;
        try
        {
            result = await _git.RunAsync(null, ["clone", "--bare", "--quiet", "--no-hardlinks", "--", job.Repo.CloneUrl, repoDir],
                auth, TimeSpan.FromMinutes(_options.CloneTimeoutMinutes), guard.Token);
        }
        catch (OperationCanceledException) when (tooBig)
        {
            throw new TraceException($"The repository is larger than this host accepts ({_options.MaxRepoSizeMb:N0} MB).");
        }
        finally
        {
            guard.Cancel();
            await watchdog;
        }

        if (result.TimedOut) throw new TraceException($"The clone did not finish within {_options.CloneTimeoutMinutes} minutes.");
        if (!result.Ok && AccessProbeService.SaysSlowDown(result.StdErr.ToLowerInvariant()))
            throw new TraceException(AccessProbeService.SlowDownMessage(job.Repo.Host, _gate.SlowDown(job.Repo.Host)));
        if (!result.Ok)
        {
            var message = AccessProbeService.Redact(result.StdErr, job.Credential).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
            _log.LogWarning("Trace {Id}: clone failed with exit code {Code}", job.Id, result.ExitCode);
            throw new TraceException("The repository could not be cloned" + (message.Length > 0 ? ": " + ReportBuilder.Clip(message, 200) : "."));
        }
    }
}
