using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>A whole trace, from the clone to the stored report, over the fixture repository.</summary>
public class TraceEngineTests(FixtureRepo fx) : IClassFixture<FixtureRepo>
{
    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("A trace of a local repository must not call anyone.");
    }

    private sealed record Rig(TraceEngine Engine, ReportStore Store, WorkspaceManager Workspace, string Work, string Data, UsageLooks Looks, PlanUsageService Usage);

    private Rig Build(string name)
    {
        var work = Path.Combine(fx.Root, name, "work");
        var data = Path.Combine(fx.Root, name, "data");
        Directory.CreateDirectory(work);
        var options = Options.Create(new TracerOptions { WorkPath = work, AllowLocalPaths = true });
        var workspace = new WorkspaceManager(options, NullLogger<WorkspaceManager>.Instance);
        var git = new GitRunner(options, workspace);
        var gate = new HostGate(TimeProvider.System, TimeSpan.Zero);
        var provider = new ProviderClient(new HttpClient(new NoNetwork()), Options.Create(new GitHubOptions()), gate,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<ProviderClient>.Instance);
        var store = new ReportStore(data, options.Value, 30, NullLogger<ReportStore>.Instance);
        var usage = new PlanUsageService(provider, gate, NullLogger<PlanUsageService>.Instance);
        var looks = new UsageLooks(new MemoryCache(new MemoryCacheOptions()));
        return new Rig(new TraceEngine(git, workspace, provider, store, gate, looks, options, NullLogger<TraceEngine>.Instance), store, workspace, work, data, looks, usage);
    }

    [Fact]
    public async Task The_credential_a_trace_was_lent_is_wiped_when_it_ends()
    {
        var rig = Build("wiped");
        var lent = new RepoCredential(null, Fake.GitHubToken(17));
        var job = new TraceJob
        {
            Repo = new RepoReferenceParser(allowLocal: true).Parse(fx.Dir).Repo!,
            Probe = new AccessProbe { State = AccessState.Public, Message = "", DefaultBranch = "main", Refs = "refs-of-the-fixture" },
            Credential = lent,
            AccessMode = "token",
        };

        await rig.Engine.RunAsync(job, default);

        Assert.Equal(TraceState.Done, job.State);
        Assert.True(lent.IsWiped);
        Assert.Contains(job.Ledger, e => e.Text.StartsWith("Credential discarded from memory"));
    }

    [Fact]
    public async Task A_look_beside_a_trace_wipes_its_own_copy_of_the_access_and_never_fails_the_trace()
    {
        var rig = Build("look");
        var lent = new RepoCredential(null, Fake.GitHubToken(18));
        var copy = lent.Copy()!;
        var runner = new UsageLookRunner(rig.Usage, rig.Looks, new Lifetime(), NullLogger<UsageLookRunner>.Instance);
        var github = new RepoReferenceParser().Parse("octocat/hello-world").Repo!;
        var job = Job();

        // The provider refuses to call anyone, so the look fails half way: the copy goes all the same, the original
        // (git's, for a private repository) is untouched, and the trace finishes as if nothing happened.
        job.Look = runner.Start(github, copy, "token", GitHubGrants.NewHandle(), job);
        await rig.Engine.RunAsync(job, default);
        await job.Look;

        Assert.Equal(TraceState.Done, job.State);
        Assert.True(copy.IsWiped);
        Assert.False(lent.IsWiped);
        Assert.Null(job.LookId);
        Assert.Equal("done", job.Phase("usage").State);
        Assert.Equal(UsageLookRunner.NotRead, job.Phase("usage").Detail);   // a neutral sentence: anyone watching may read it
    }

    private sealed class Lifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private TraceJob Job(string mode = "public", string? repoId = null) => new()
    {
        Repo = new RepoReferenceParser(allowLocal: true).Parse(fx.Dir).Repo!,
        Probe = new AccessProbe { State = AccessState.Public, Message = "", DefaultBranch = "main", Refs = "refs-of-the-fixture" },
        AccessMode = mode,
        RepoId = repoId,
    };

    private static string[] Clones(string work) => Directory.GetDirectories(Path.Combine(work, "ark-repo-tracer"), "trace-*");

    [Fact]
    public async Task A_trace_files_its_report_by_name_and_leaves_no_copy_of_the_code()
    {
        var rig = Build("public");
        var job = Job();

        await rig.Engine.RunAsync(job, default);

        Assert.Equal(TraceState.Done, job.State);
        Assert.Matches(@"^local/repo/report/\d{8}-\d{6}-\d{5}$", job.ReportFolder);
        Assert.Empty(Clones(rig.Work));                                                   // the clone is gone…
        Assert.Contains(job.Ledger, e => e.Text.Contains("nothing of it is left"));       // …and the report says it was checked
        Assert.Equal("done", job.Phase("wipe").State);
        Assert.Equal("skipped", job.Phase("usage").State);                               // plan and usage: GitHub.com only, and nobody was called

        var card = rig.Store.Latest("local/repo")!;
        Assert.Equal(job.ReportFolder, card.Folder);
        Assert.Equal("refs-of-the-fixture", card.Refs);
        Assert.Equal(card.Grade, rig.Store.Badge("local/repo")!.Grade);
        Assert.Equal(job.ReportFolder, rig.Store.FolderOfTrace(job.Id));
        Assert.True(rig.Store.MayDelete(card.RepoKey, card.Stamp, [job.OwnerKey]));
        Assert.False(rig.Store.MayDelete(card.RepoKey, card.Stamp, [job.Id]));

        // Nothing from the repository's files is on disk any more: only the report folder.
        var kept = Directory.EnumerateFiles(rig.Data, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(["badge.json", "card.json", "report.json"], kept);
        var report = await rig.Store.GetAsync(card.RepoKey, card.Stamp);
        Assert.Equal(8, report!.Overview.Commits);
        Assert.Contains(report.Access.Events, e => e.Text.Contains("nothing of it is left"));
    }

    [Fact]
    public async Task A_trace_that_needed_a_credential_is_filed_under_a_key_not_under_the_name()
    {
        var rig = Build("private");
        var job = Job(mode: "token");

        await rig.Engine.RunAsync(job, default);

        Assert.Equal(TraceState.Done, job.State);
        Assert.StartsWith($"private/{job.Id}/report/", job.ReportFolder);
        Assert.Null(rig.Store.Latest("local/repo"));
        Assert.Null(rig.Store.Badge("local/repo"));
        Assert.False(Directory.Exists(Path.Combine(rig.Data, "local")));
        Assert.Empty(Clones(rig.Work));
    }

    [Fact]
    public async Task A_trace_with_lent_access_does_not_score_ci_success_so_its_score_is_the_same_whoever_lends()
    {
        var gated = Build("ci-lent");
        var job = Job(mode: "token");
        await gated.Engine.RunAsync(job, default);
        var report = await gated.Store.GetAsync(job.Report!.RepoKey, job.Report.Stamp);

        Assert.True(report!.Reliability.Ci.LentAccess);
        Assert.True(report.Score.Inputs!.CiLentAccess);
        var outcome = report.Score.Dimensions.Single(d => d.Key == "reliability").Rules.Single(o => o.Rule == Analysis.ScoreRuleBook.CiSuccess.Id);
        Assert.Equal(Analysis.ScoreRuleBook.NotApplicable, outcome.State);

        // A public repository's runs are read the same way for anyone, so there it stays a rule like any other.
        var open = Build("ci-public");
        var anyone = Job();
        await open.Engine.RunAsync(anyone, default);
        var publicReport = await open.Store.GetAsync(anyone.Report!.RepoKey, anyone.Report.Stamp);
        Assert.False(publicReport!.Reliability.Ci.LentAccess);
        Assert.False(publicReport.Score.Inputs!.CiLentAccess);
    }

    [Fact]
    public async Task A_private_repository_keeps_one_address_from_trace_to_trace()
    {
        var rig = Build("private-key");
        const string repoId = "0123456789abcdef0123456789abcdef";
        var first = Job(mode: "token", repoId);
        var second = Job(mode: "token", repoId);

        await rig.Engine.RunAsync(first, default);
        await rig.Engine.RunAsync(second, default);

        Assert.StartsWith($"private/{repoId}/report/", first.ReportFolder);
        Assert.StartsWith($"private/{repoId}/report/", second.ReportFolder);
        Assert.NotEqual(first.ReportFolder, second.ReportFolder);
        // One badge for the repository, at the key, showing the newer of the two.
        Assert.Equal(second.ReportFolder, rig.Store.Latest($"private/{repoId}")!.Folder);
        Assert.Equal(second.Report!.Stamp, rig.Store.Badge($"private/{repoId}")!.Stamp);
        Assert.Null(rig.Store.Badge("local/repo"));
        Assert.Empty(Clones(rig.Work));
    }

    [Fact]
    public async Task A_trace_that_fails_or_is_cancelled_leaves_no_copy_either()
    {
        var rig = Build("failed");
        var missing = Job();
        var gone = new TraceJob
        {
            Repo = new RepoReferenceParser(allowLocal: true).Parse(Path.Combine(fx.Root, "no-such-repository")).Repo!,
            Probe = missing.Probe,
        };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await rig.Engine.RunAsync(gone, default);
        await rig.Engine.RunAsync(missing, cancelled.Token);

        Assert.Equal(TraceState.Failed, gone.State);
        Assert.Equal(TraceState.Cancelled, missing.State);
        Assert.Empty(Clones(rig.Work));
        Assert.Null(rig.Store.Latest("local/repo"));
    }

    [Fact]
    public void A_clone_whose_deletion_was_missed_is_swept_but_one_in_use_is_not()
    {
        var rig = Build("sweep");
        var inUse = rig.Workspace.Create("aaaa");
        File.WriteAllText(Path.Combine(inUse, "pack"), "x");
        var left = Path.Combine(rig.Work, "ark-repo-tracer", "trace-left-by-a-crash");
        Directory.CreateDirectory(Path.Combine(left, "repo.git", "objects"));
        var readOnly = Path.Combine(left, "repo.git", "objects", "pack-1.pack");
        File.WriteAllText(readOnly, "x");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);   // as git writes its packs

        Assert.Equal(1, rig.Workspace.PurgeLeftovers());

        Assert.False(Directory.Exists(left));
        Assert.True(Directory.Exists(inUse));
        Assert.True(rig.Workspace.Release(inUse));
        Assert.False(Directory.Exists(inUse));
        Assert.Equal(0, rig.Workspace.PurgeLeftovers());
    }
}

public class ProbeTests
{
    private const string Listing = "ref: refs/heads/main\tHEAD\n1111111111111111111111111111111111111111\tHEAD\n1111111111111111111111111111111111111111\trefs/heads/main\n2222222222222222222222222222222222222222\trefs/tags/v1.0.0\n";

    [Fact]
    public void The_same_branches_and_tags_give_the_same_fingerprint()
    {
        var shuffled = string.Join("\r\n", Listing.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse());

        Assert.Equal(AccessProbeService.RefsFingerprint(Listing), AccessProbeService.RefsFingerprint(shuffled));
        Assert.Matches("^[a-f0-9]{32}$", AccessProbeService.RefsFingerprint(Listing));
    }

    [Theory]
    [InlineData("1111111111111111111111111111111111111111\trefs/heads/main", "3333333333333333333333333333333333333333\trefs/heads/main")]   // a push
    [InlineData("2222222222222222222222222222222222222222\trefs/tags/v1.0.0\n", "")]                                                          // a tag deleted
    [InlineData("refs/tags/v1.0.0", "refs/tags/v1.0.1")]                                                                                      // a tag renamed
    public void Any_push_move_or_deletion_changes_it(string from, string to)
    {
        Assert.NotEqual(AccessProbeService.RefsFingerprint(Listing), AccessProbeService.RefsFingerprint(Listing.Replace(from, to)));
    }

    [Theory]
    [InlineData("fatal: unable to access 'https://github.com/a/b.git/': The requested URL returned error: 429", true)]
    [InlineData("error: RPC failed; HTTP 429 curl 22 The requested URL returned error: 429", true)]
    [InlineData("remote: Too Many Requests", true)]
    [InlineData("remote: You have exceeded a secondary rate limit.", true)]
    [InlineData("fatal: repository 'https://github.com/a/b.git/' not found", false)]
    [InlineData("fatal: Authentication failed for 'https://github.com/a/b.git/'", false)]
    public void Git_being_told_to_slow_down_is_recognised(string stderr, bool want)
    {
        Assert.Equal(want, AccessProbeService.SaysSlowDown(stderr.ToLowerInvariant()));
    }
}
