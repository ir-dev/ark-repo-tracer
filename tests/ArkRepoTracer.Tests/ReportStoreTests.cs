using System.Text.Json;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

public sealed class ReportStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ark-rt-store-" + Guid.NewGuid().ToString("N"));

    private ReportStore Store(int retainDays = 30, bool list = false) =>
        new(_root, new TracerOptions { ListPublicReports = list }, retainDays, NullLogger<ReportStore>.Instance);

    private static TraceReport Report(string repoKey = "github/acme/fixture", string grade = "B", int overall = 78, DateTimeOffset? at = null, string? refs = "refs-1") => new()
    {
        RepoKey = repoKey,
        Refs = refs,
        EngineVersion = "1.0.0",
        GeneratedAt = at ?? DateTimeOffset.UtcNow,
        Repo = new RepoSummary { Name = "acme/fixture", Provider = "GitHub", Host = "github.com", WebUrl = "https://github.com/acme/fixture" },
        Score = new ScoreCard { Grade = grade, Overall = overall, RuleBook = 2 },
    };

    private const string TraceId = "0123456789abcdef0123456789abcdef", OwnerKey = "fedcba9876543210fedcba9876543210", Stranger = "00000000000000000000000000000000";

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_report_is_stored_in_the_folder_its_address_names()
    {
        var store = Store();
        var at = new DateTimeOffset(2026, 12, 5, 14, 30, 15, TimeSpan.Zero).AddTicks(1234567);

        var card = await store.SaveAsync(Report(at: at));

        Assert.Equal("github/acme/fixture/report/20261205-143015-12345", card.Folder);
        Assert.True(File.Exists(Path.Combine(_root, "github", "acme", "fixture", "report", "20261205-143015-12345", "report.json")));
        Assert.True(File.Exists(Path.Combine(_root, "github", "acme", "fixture", "badge.json")));
        var back = await store.GetAsync("github/acme/fixture", "20261205-143015-12345");
        Assert.Equal("20261205-143015-12345", back!.Stamp);
        Assert.Equal(ReportAddress.Truncate(at), back.GeneratedAt);
    }

    [Fact]
    public async Task Two_reports_in_the_same_instant_get_two_folders()
    {
        var store = Store();
        var at = new DateTimeOffset(2026, 12, 5, 14, 30, 15, TimeSpan.Zero);

        var first = await store.SaveAsync(Report(at: at));
        var second = await store.SaveAsync(Report(at: at));

        Assert.Equal("20261205-143015-00000", first.Stamp);
        Assert.Equal("20261205-143015-00001", second.Stamp);
    }

    [Fact]
    public async Task The_badge_always_shows_the_newest_trace()
    {
        var store = Store();
        var now = DateTimeOffset.UtcNow;
        Assert.Null(store.Badge("github/acme/fixture"));

        await store.SaveAsync(Report(grade: "C", overall: 61, at: now.AddDays(-2)));
        Assert.Equal("C", store.Badge("github/acme/fixture")!.Grade);

        var newest = await store.SaveAsync(Report(grade: "A", overall: 90, at: now));
        Assert.Equal("A", store.Badge("github/acme/fixture")!.Grade);

        // A report that arrives late for an older moment does not take the badge back.
        await store.SaveAsync(Report(grade: "F", overall: 20, at: now.AddDays(-1)));
        Assert.Equal("A", store.Badge("github/acme/fixture")!.Grade);
        Assert.Equal(newest.Stamp, store.Latest("github/acme/fixture")!.Stamp);
    }

    [Fact]
    public async Task Old_reports_are_removed_but_the_newest_stays_as_the_evidence_for_the_badge()
    {
        var store = Store(retainDays: 30);
        var now = DateTimeOffset.UtcNow;
        var oldest = await store.SaveAsync(Report(grade: "C", overall: 61, at: now.AddDays(-60)));
        var newest = await store.SaveAsync(Report(grade: "B", overall: 78, at: now.AddDays(-40)));

        // Both are past their thirty days. Only the one the badge was not made from goes.
        Assert.Equal(1, store.PurgeExpired());

        Assert.Null(await store.GetAsync(oldest.RepoKey, oldest.Stamp));
        Assert.NotNull(await store.GetAsync(newest.RepoKey, newest.Stamp));
        Assert.Equal(newest.Stamp, store.Latest(newest.RepoKey)!.Stamp);
        Assert.Equal(("B", 78, newest.Stamp), (store.Badge(newest.RepoKey)!.Grade, store.Badge(newest.RepoKey)!.Overall, store.Badge(newest.RepoKey)!.Stamp));
        Assert.Equal(0, store.PurgeExpired());
        // …and both the badge and its report are still there after a restart.
        var restarted = Store(retainDays: 30);
        Assert.Equal(0, restarted.PurgeExpired());
        Assert.Equal(restarted.Badge(newest.RepoKey)!.Stamp, restarted.Latest(newest.RepoKey)!.Stamp);
    }

    [Fact]
    public async Task A_newer_trace_takes_over_as_the_evidence_and_the_old_one_then_goes()
    {
        var store = Store(retainDays: 30);
        var old = await store.SaveAsync(Report(grade: "B", overall: 78, at: DateTimeOffset.UtcNow.AddDays(-40)));
        Assert.Equal(0, store.PurgeExpired());

        var fresh = await store.SaveAsync(Report(grade: "A", overall: 90));

        Assert.Equal(1, store.PurgeExpired());
        Assert.Null(store.Card(old.RepoKey, old.Stamp));
        Assert.Equal(("A", fresh.Stamp), (store.Badge(fresh.RepoKey)!.Grade, store.Latest(fresh.RepoKey)!.Stamp));
    }

    [Fact]
    public async Task A_private_repository_keeps_its_newest_report_and_its_badge_too()
    {
        var store = Store(retainDays: 30);
        var key = ReportAddress.PrivateKey(TraceId);
        var older = await store.SaveAsync(Report(repoKey: key, grade: "C", at: DateTimeOffset.UtcNow.AddDays(-45)));
        var newer = await store.SaveAsync(Report(repoKey: key, grade: "B", at: DateTimeOffset.UtcNow.AddDays(-40)));

        Assert.Equal(1, store.PurgeExpired());

        Assert.Null(store.Card(key, older.Stamp));
        Assert.Equal(("B", newer.Stamp), (store.Badge(key)!.Grade, store.Latest(key)!.Stamp));
    }

    [Fact]
    public async Task With_retention_switched_off_nothing_is_removed()
    {
        var store = Store(retainDays: 0);
        await store.SaveAsync(Report(at: DateTimeOffset.UtcNow.AddDays(-400)));
        await store.SaveAsync(Report(at: DateTimeOffset.UtcNow.AddDays(-300)));

        Assert.Equal(0, store.PurgeExpired());
    }

    [Fact]
    public async Task Deleting_the_newest_report_moves_the_badge_back_and_the_last_one_takes_it_away()
    {
        var store = Store();
        var now = DateTimeOffset.UtcNow;
        var older = await store.SaveAsync(Report(grade: "C", overall: 61, at: now.AddHours(-1)));
        var newer = await store.SaveAsync(Report(grade: "A", overall: 90, at: now));

        Assert.True(store.Delete(newer.RepoKey, newer.Stamp));
        Assert.Equal("C", store.Badge(older.RepoKey)!.Grade);

        Assert.True(store.Delete(older.RepoKey, older.Stamp));
        Assert.Null(store.Badge(older.RepoKey));
        Assert.False(Directory.Exists(Path.Combine(_root, "github")));
        Assert.False(store.Delete(older.RepoKey, older.Stamp));
    }

    [Fact]
    public async Task Only_the_visitor_who_started_the_trace_may_delete_a_report_filed_by_name()
    {
        var store = Store();
        var card = await store.SaveAsync(Report(), TraceId, OwnerKey);

        Assert.True(store.MayDelete(card.RepoKey, card.Stamp, [Stranger, OwnerKey]));
        Assert.False(store.MayDelete(card.RepoKey, card.Stamp, [Stranger]));
        Assert.False(store.MayDelete(card.RepoKey, card.Stamp, []));
        // Knowing the id the trace was watched under is not enough: other visitors were given it too.
        Assert.False(store.MayDelete(card.RepoKey, card.Stamp, [TraceId]));
        // The secret itself is not on disk, only its hash.
        Assert.DoesNotContain(OwnerKey, File.ReadAllText(Path.Combine(_root, "github", "acme", "fixture", "report", card.Stamp, "card.json")));
    }

    [Fact]
    public async Task A_private_report_can_be_deleted_by_whoever_holds_its_link()
    {
        var store = Store();
        var card = await store.SaveAsync(Report(repoKey: ReportAddress.PrivateKey(TraceId)), TraceId, OwnerKey);

        Assert.True(store.MayDelete(card.RepoKey, card.Stamp, []));
    }

    [Fact]
    public async Task An_unchanged_repository_gets_its_report_again_instead_of_a_second_clone()
    {
        var store = Store();
        var card = await store.SaveAsync(Report(refs: "refs-1"));
        var day = TimeSpan.FromHours(24);

        Assert.Equal(card.Stamp, store.FindUnchanged("github/acme/fixture", "refs-1", "1.0.0", 2, day)!.Stamp);
        Assert.Null(store.FindUnchanged("github/acme/fixture", "refs-2", "1.0.0", 2, day));          // something was pushed
        Assert.Null(store.FindUnchanged("github/acme/fixture", "refs-1", "1.1.0", 2, day));          // the engine has learned something
        Assert.Null(store.FindUnchanged("github/acme/fixture", "refs-1", "1.0.0", 3, day));          // the rule book has changed
        Assert.Null(store.FindUnchanged("github/acme/other", "refs-1", "1.0.0", 2, day));
        Assert.Null(store.FindUnchanged("github/acme/fixture", null, "1.0.0", 2, day));
        Assert.Null(store.FindUnchanged("github/acme/fixture", "refs-1", "1.0.0", 2, TimeSpan.Zero));  // switched off
    }

    [Fact]
    public async Task Of_two_reports_of_the_same_refs_the_one_that_measured_more_is_reused()
    {
        var store = Store();
        var fuller = await store.SaveAsync(Report(at: DateTimeOffset.UtcNow.AddMinutes(-10)));
        var partial = Report();
        partial.Score.Unmeasured.Add(new UnmeasuredCheck("rel.ci-success", "CI success", "GitHub did not answer when asked for the runs"));
        await store.SaveAsync(partial);

        Assert.Equal(fuller.Stamp, store.FindUnchanged("github/acme/fixture", "refs-1", "1.0.0", 2, TimeSpan.FromHours(24))!.Stamp);
    }

    [Fact]
    public async Task A_report_older_than_the_window_is_not_reused_and_a_private_one_never_is()
    {
        var store = Store(retainDays: 0);
        await store.SaveAsync(Report(refs: "refs-1", at: DateTimeOffset.UtcNow.AddHours(-30)));
        var key = ReportAddress.PrivateKey(TraceId);
        await store.SaveAsync(Report(repoKey: key, refs: "refs-1"));

        Assert.Null(store.FindUnchanged("github/acme/fixture", "refs-1", "1.0.0", 2, TimeSpan.FromHours(24)));
        Assert.Null(store.FindUnchanged(key, "refs-1", "1.0.0", 2, TimeSpan.FromHours(24)));
    }

    [Fact]
    public async Task Everything_is_found_again_after_a_restart()
    {
        var card = await Store().SaveAsync(Report(), TraceId, OwnerKey);

        var store = Store();

        Assert.Equal(card.Folder, store.FolderOfTrace(TraceId));
        Assert.Equal(card.Stamp, store.Latest(card.RepoKey)!.Stamp);
        Assert.True(store.MayDelete(card.RepoKey, card.Stamp, [OwnerKey]));
        Assert.NotNull(await store.GetAsync(card.RepoKey, card.Stamp));
        Assert.Null(store.FolderOfTrace(Stranger));
        Assert.Null(store.FolderOfTrace("../../etc/passwd"));
    }

    [Fact]
    public async Task A_save_that_was_cut_short_is_cleared_at_the_next_start()
    {
        var card = await Store().SaveAsync(Report());
        var half = Path.Combine(_root, "github", "acme", "fixture", "report", "20200101-000000-00000");
        Directory.CreateDirectory(half);
        File.WriteAllText(Path.Combine(half, "report.tmp"), "{");

        var store = Store();

        Assert.False(Directory.Exists(half));
        Assert.NotNull(await store.GetAsync(card.RepoKey, card.Stamp));
    }

    [Theory]
    [InlineData("github/acme/fixture", "../../../../etc")]
    [InlineData("../../etc", "20261205-143015-12345")]
    [InlineData("github/acme/..", "20261205-143015-12345")]
    public async Task A_made_up_address_reaches_nothing(string repoKey, string stamp)
    {
        var store = Store();
        await store.SaveAsync(Report());

        Assert.Null(await store.GetAsync(repoKey, stamp));
        Assert.Null(store.Card(repoKey, stamp));
        Assert.False(store.Delete(repoKey, stamp));
        Assert.False(store.MayDelete(repoKey, stamp, [OwnerKey]));
    }

    [Fact]
    public async Task A_report_without_a_valid_key_is_not_stored()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store().SaveAsync(Report(repoKey: "github/../../etc")));
        await Assert.ThrowsAsync<ArgumentException>(() => Store().SaveAsync(Report(repoKey: "")));
    }

    [Fact]
    public async Task Private_reports_are_never_listed()
    {
        var store = Store(list: true);
        await store.SaveAsync(Report());
        await store.SaveAsync(Report(repoKey: ReportAddress.PrivateKey(TraceId)));

        var listed = Assert.Single(store.RecentPublic(8));
        Assert.Equal("github/acme/fixture", listed.RepoKey);
        Assert.Empty(Store(list: false).RecentPublic(8));
    }

    [Fact]
    public async Task Reports_from_before_the_folders_are_moved_into_them()
    {
        Directory.CreateDirectory(_root);
        var at = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        var old = Report(repoKey: "", at: at);
        old.Access = new AccessLedger { Mode = "public" };
        File.WriteAllText(Path.Combine(_root, TraceId + ".json"), JsonSerializer.Serialize(old, ReportStore.Json));
        File.WriteAllText(Path.Combine(_root, TraceId + ".card"), "{}");
        var lent = Report(repoKey: "", at: at);
        lent.Access = new AccessLedger { Mode = "token" };
        File.WriteAllText(Path.Combine(_root, OwnerKey + ".json"), JsonSerializer.Serialize(lent, ReportStore.Json));

        var store = Store(retainDays: 0);

        Assert.Equal("github/acme/fixture/report/20261120-090000-00000", store.FolderOfTrace(TraceId));
        Assert.StartsWith($"private/{OwnerKey}/report/", store.FolderOfTrace(OwnerKey));
        Assert.Empty(Directory.EnumerateFiles(_root));
        Assert.NotNull(await store.GetAsync("github/acme/fixture", "20261120-090000-00000"));
    }

    // ---------- what leaves this host with a build, and in the Markdown export ----------

    [Fact]
    public void Nothing_the_app_keeps_is_copied_into_a_build_or_a_publish_folder()
    {
        // The Web SDK makes every **/*.json Content (copied to bin and to publish), which would carry private reports and
        // account records along. App_Data is taken out of both Content and None.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "ArkRepoTracer", "ArkRepoTracer.csproj"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(dir!.FullName, "src", "ArkRepoTracer", "ArkRepoTracer.csproj"));
        var removed = project.Descendants().Where(e => e.Attribute("Remove")?.Value == @"App_Data\**").Select(e => e.Name.LocalName).ToList();

        Assert.Contains("Content", removed);
        Assert.Contains("None", removed);
    }

    [Fact]
    public void The_markdown_scorecard_gives_no_score_to_a_dimension_the_overall_score_left_out()
    {
        var report = Report();
        report.Score.Dimensions =
        [
            new Dimension { Key = "security", Name = "Security", Weight = 20, Score = 79, Grade = "C", Effective = 0, NotMeasured = true, Coverage = 0.48,
                Summary = "Not measured: only 48% of its points could be read." },
            new Dimension { Key = "reliability", Name = "Reliability", Weight = 15, Score = 92, Grade = "A", Effective = 15, Coverage = 1 },
        ];

        var md = ArkRepoTracer.Controllers.ReportController.ToMarkdown(report);

        Assert.Contains("| Security | n/a |  |", md);
        Assert.DoesNotContain("| Security | 79 |", md);
        Assert.Contains("| Reliability | 92 | A |", md);

        // A report from before the rule book has no effective weights: there the weight decides, as it did.
        report.Score.RuleBook = 0;
        report.Score.Dimensions = [new Dimension { Key = "testing", Name = "Testing", Weight = 0, Score = 100, Grade = "A" }, new Dimension { Key = "craft", Name = "Craft", Weight = 10, Score = 70, Grade = "C" }];
        var old = ArkRepoTracer.Controllers.ReportController.ToMarkdown(report);
        Assert.Contains("| Testing | n/a |  |", old);
        Assert.Contains("| Craft | 70 | C |", old);
    }
}
