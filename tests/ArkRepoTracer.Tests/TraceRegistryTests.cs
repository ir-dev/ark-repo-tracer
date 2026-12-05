using System.Globalization;
using System.Net;
using Ark.Rapid;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

/// <summary>The host's own record: the key each repository is known by, and who asked for which trace.</summary>
public sealed class TraceRegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ark-rt-registry-" + Guid.NewGuid().ToString("N"));

    private string DbFile => Path.Combine(_dir, TraceRegistry.FileName);

    private TraceRegistry Registry() => new(DbFile, NullLogger<TraceRegistry>.Instance);

    private static RepoRef Repo(string text = "acme/fixture") => new RepoReferenceParser().Parse(text).Repo!;

    private const string Safari = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Safari/605.1.15";
    private static readonly ClientInfo Visitor = new("203.0.113.7", Safari, ClientInfo.Describe(Safari));

    private static TraceJob Job() => new()
    {
        Repo = Repo(),
        Probe = new AccessProbe { State = AccessState.Public, Message = "", DefaultBranch = "main" },
    };

    /// <summary>The rows as they are on disk, read the way the host's owner would read them.</summary>
    private async Task<List<dynamic>> Rows(string table)
    {
        var db = new SqliteManager(new SqliteConnectionStringBuilder { DataSource = DbFile }.ToString());
        return ((IEnumerable<dynamic>)await db.SelectAsync($"SELECT * FROM {table} ORDER BY rowid;")).ToList();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_repository_gets_one_key_that_cannot_be_guessed_and_keeps_it()
    {
        var registry = Registry();

        var id = await registry.RepoIdAsync(Repo("acme/fixture"), isPrivate: false);
        var again = await registry.RepoIdAsync(Repo("https://github.com/Acme/Fixture.git"), isPrivate: false);
        var other = await registry.RepoIdAsync(Repo("acme/other"), isPrivate: false);

        Assert.Matches("^[a-f0-9]{32}$", id);
        Assert.True(ReportAddress.IsRepoKey(ReportAddress.PrivateKey(id!)));
        Assert.Equal(id, again);
        Assert.NotEqual(id, other);
        // …and it is the same after a restart.
        Assert.Equal(id, await Registry().RepoIdAsync(Repo("acme/fixture"), isPrivate: false));
        Assert.Equal(2, (await Rows("repos")).Count);
    }

    [Fact]
    public async Task The_badge_has_a_key_of_its_own_and_nothing_leads_from_it_to_the_reports()
    {
        var registry = Registry();
        var id = await registry.RepoIdAsync(Repo(), isPrivate: true);

        var badge = await registry.BadgeIdAsync(id);

        Assert.Matches("^[a-f0-9]{32}$", badge);
        Assert.NotEqual(id, badge);
        Assert.Equal(badge, await registry.BadgeIdAsync(id));                       // one key, kept
        Assert.Equal($"private/{id}", await registry.BadgeTargetAsync(badge));      // the host can find the reports from it…
        Assert.Null(await registry.BadgeTargetAsync(id));                           // …but the reports' key is not a badge key,
        Assert.Null(await registry.BadgeIdAsync(badge));                            // and the badge key is not a repository's
        Assert.Null(await registry.BadgeTargetAsync("00000000000000000000000000000000"));
        Assert.Null(await registry.BadgeTargetAsync("../../etc/passwd"));
        Assert.Null(await registry.BadgeIdAsync(null));
        // Both are found again after a restart, with nothing remembered in between.
        var restarted = Registry();
        Assert.Equal($"private/{id}", await restarted.BadgeTargetAsync(badge));
        Assert.Equal(badge, await restarted.BadgeIdAsync(id));
    }

    [Fact]
    public async Task A_badge_follows_its_repository_when_it_turns_public_or_private()
    {
        var registry = Registry();
        var id = await registry.RepoIdAsync(Repo(), isPrivate: true);
        var badge = await registry.BadgeIdAsync(id);
        Assert.Equal($"private/{id}", await registry.BadgeTargetAsync(badge));

        await registry.RepoIdAsync(Repo(), isPrivate: false);
        Assert.Equal("github/acme/fixture", await registry.BadgeTargetAsync(badge));
        Assert.Equal("github/acme/fixture", await Registry().BadgeTargetAsync(badge));

        await registry.RepoIdAsync(Repo(), isPrivate: true);
        Assert.Equal($"private/{id}", await registry.BadgeTargetAsync(badge));
        Assert.Equal(badge, await registry.BadgeIdAsync(id));
    }

    [Fact]
    public async Task A_record_from_before_badges_had_their_own_key_is_brought_up_to_date()
    {
        // The file as the first version made it: no badge_id column, and a repository already in it.
        Directory.CreateDirectory(_dir);
        const string id = "0123456789abcdef0123456789abcdef", other = "fedcba9876543210fedcba9876543210";
        var db = new SqliteManager(new SqliteConnectionStringBuilder { DataSource = DbFile }.ToString());
        await db.ExecuteAsync("CREATE TABLE repos (repo_id TEXT PRIMARY KEY NOT NULL, repo_key TEXT UNIQUE NOT NULL, provider TEXT, repo_host TEXT, repo_name TEXT, visibility TEXT NOT NULL, first_seen_utc TEXT, last_seen_utc TEXT);");
        await db.ExecuteAsync($"INSERT INTO repos (repo_id, repo_key, provider, repo_host, repo_name, visibility) VALUES ('{id}', 'github/acme/fixture', 'GitHub', 'github.com', 'acme/fixture', 'private'), ('{other}', 'github/acme/other', 'GitHub', 'github.com', 'acme/other', 'private');");

        var registry = Registry();

        // Asked for by the report page: the key is made then.
        var badge = await registry.BadgeIdAsync(id);
        Assert.Matches("^[a-f0-9]{32}$", badge);
        Assert.Equal($"private/{id}", await Registry().BadgeTargetAsync(badge));
        // Or at the next trace, which keeps the repository's own key.
        Assert.Equal(other, await registry.RepoIdAsync(Repo("acme/other"), isPrivate: true));
        var second = await registry.BadgeIdAsync(other);
        Assert.NotEqual(badge, second);
        Assert.Equal([badge, second], (await Rows("repos")).Select(r => (string)r.badge_id));
    }

    [Fact]
    public async Task Whether_a_repository_is_public_or_private_is_recorded_and_follows_a_change()
    {
        var registry = Registry();

        var id = await registry.RepoIdAsync(Repo(), isPrivate: true);
        var row = Assert.Single(await Rows("repos"));
        Assert.Equal(("github/acme/fixture", "GitHub", "github.com", "acme/fixture", "private"),
            ((string)row.repo_key, (string)row.provider, (string)row.repo_host, (string)row.repo_name, (string)row.visibility));

        Assert.Equal(id, await registry.RepoIdAsync(Repo(), isPrivate: false));
        Assert.Equal("public", (string)Assert.Single(await Rows("repos")).visibility);
    }

    [Fact]
    public async Task A_request_is_recorded_with_its_time_its_address_and_its_browser()
    {
        var registry = Registry();
        var before = DateTime.UtcNow.AddSeconds(-2);
        var id = await registry.RepoIdAsync(Repo(), isPrivate: true);

        await registry.RecordAsync(Repo(), id, isPrivate: true, "token", Visitor, "queued", traceId: "0123456789abcdef0123456789abcdef");

        var row = Assert.Single(await Rows("trace_log"));
        Assert.Equal(("queued", "203.0.113.7", "desktop · macOS · Safari", Safari), ((string)row.outcome, (string)row.client_ip, (string)row.device, (string)row.user_agent));
        Assert.Equal((id, "github/acme/fixture", "GitHub", "private", "token"), ((string)row.repo_id, (string)row.repo_key, (string)row.provider, (string)row.visibility, (string)row.access_mode));
        Assert.Equal("0123456789abcdef0123456789abcdef", (string)row.trace_id);
        var at = DateTime.Parse((string)row.requested_utc, CultureInfo.InvariantCulture);
        Assert.InRange(at, before, DateTime.UtcNow.AddSeconds(2));
        Assert.Null((object?)row.finished_utc);
    }

    [Fact]
    public async Task The_end_of_a_trace_completes_its_own_row_and_leaves_the_others_alone()
    {
        var registry = Registry();
        var job = Job();
        var id = await registry.RepoIdAsync(job.Repo, isPrivate: false);
        await registry.RecordAsync(job.Repo, id, false, "public", Visitor, "queued", job.Id);
        await registry.RecordAsync(job.Repo, id, false, "public", Visitor with { Ip = "198.51.100.9" }, "joined", job.Id);

        job.State = TraceState.Done;
        job.StartedAt = DateTimeOffset.UtcNow.AddSeconds(-12.34);
        job.FinishedAt = DateTimeOffset.UtcNow;
        job.Report = new ReportCard("github/acme/fixture", "20261205-143015-12345", "acme/fixture", "GitHub", false, "A", 91, 8, 3, DateTimeOffset.UtcNow);
        await registry.FinishAsync(job);

        var rows = await Rows("trace_log");
        Assert.Equal(("done", "A", 91L, "github/acme/fixture/report/20261205-143015-12345"),
            ((string)rows[0].outcome, (string)rows[0].grade, (long)rows[0].score, (string)rows[0].report));
        Assert.InRange((double)rows[0].duration_seconds, 12, 13);
        Assert.NotNull((object?)rows[0].finished_utc);
        Assert.Equal(("joined", "198.51.100.9"), ((string)rows[1].outcome, (string)rows[1].client_ip));
        Assert.Null((object?)rows[1].grade);
    }

    [Fact]
    public async Task A_trace_that_failed_or_was_turned_away_says_why()
    {
        var registry = Registry();
        var failed = Job();
        var refused = Job();
        await registry.RecordAsync(failed.Repo, null, false, "public", Visitor, "queued", failed.Id);
        await registry.RecordAsync(refused.Repo, null, false, "public", Visitor, "queued", refused.Id);

        failed.State = TraceState.Failed;
        failed.Error = "The repository could not be cloned.";
        await registry.FinishAsync(failed);
        await registry.FinishAsync(refused, refusedBecause: "The queue of traces was full.");

        var rows = await Rows("trace_log");
        Assert.Equal(("failed", "The repository could not be cloned."), ((string)rows[0].outcome, (string)rows[0].note));
        Assert.Equal(("refused", "The queue of traces was full."), ((string)rows[1].outcome, (string)rows[1].note));
    }

    [Fact]
    public async Task A_trace_cut_short_by_a_restart_is_marked_as_interrupted()
    {
        var job = Job();
        await Registry().RecordAsync(job.Repo, null, false, "public", Visitor, "queued", job.Id);
        await Registry().RecordAsync(job.Repo, null, false, "public", Visitor, "reused");

        Assert.True(await Registry().ReadyAsync());

        var rows = await Rows("trace_log");
        Assert.Equal(["interrupted", "reused"], rows.Select(r => (string)r.outcome));
    }

    [Fact]
    public async Task Text_sent_by_a_browser_is_stored_as_text_and_nothing_else()
    {
        var registry = Registry();
        const string hostile = "Mozilla'); DROP TABLE trace_log; --";

        await registry.RecordAsync(Repo(), null, false, "public", new ClientInfo("203.0.113.7", hostile, "desktop"), "queued", note: "it's \"quoted\"");
        await registry.RecordAsync(Repo(), null, false, "public", Visitor, "reused");

        var rows = await Rows("trace_log");
        Assert.Equal(2, rows.Count);
        Assert.Equal((hostile, "it's \"quoted\""), ((string)rows[0].user_agent, (string)rows[0].note));
    }

    [Fact]
    public async Task A_record_that_cannot_be_opened_does_not_stop_a_trace()
    {
        Directory.CreateDirectory(_dir);
        var blocked = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(blocked, "");
        var registry = new TraceRegistry(Path.Combine(blocked, TraceRegistry.FileName), NullLogger<TraceRegistry>.Instance);

        Assert.False(await registry.ReadyAsync());
        Assert.Null(await registry.RepoIdAsync(Repo(), isPrivate: true));
        await registry.RecordAsync(Repo(), null, true, "token", Visitor, "queued");
        await registry.FinishAsync(Job());
    }

    [Fact]
    public void The_address_is_the_one_the_connection_shows_and_the_browser_text_is_bounded()
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.7");
        http.Request.Headers.UserAgent = Safari + new string('x', 2000);

        var who = ClientInfo.Of(http);

        Assert.Equal("203.0.113.7", who.Ip);
        Assert.Equal(400, who.UserAgent.Length);
        Assert.Equal("desktop · macOS · Safari", who.Device);
        Assert.Equal(("unknown", "", "unknown"), (ClientInfo.Of(new DefaultHttpContext()).Ip, ClientInfo.Of(new DefaultHttpContext()).UserAgent, ClientInfo.Of(new DefaultHttpContext()).Device));
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36", "desktop · Windows · Chrome")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0", "desktop · Windows · Edge")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0", "desktop · Linux · Firefox")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1", "phone · iOS · Safari")]
    [InlineData("Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36", "phone · Android · Chrome")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; SM-X710) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36", "tablet · Android · Chrome")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 17_7 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.7 Mobile/15E148 Safari/604.1", "tablet · iOS · Safari")]
    [InlineData("curl/8.7.1", "script")]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)", "bot")]
    [InlineData("", "unknown")]
    public void A_user_agent_is_read_as_a_kind_of_device_a_system_and_a_browser(string userAgent, string want)
    {
        Assert.Equal(want, ClientInfo.Describe(userAgent));
    }
}
