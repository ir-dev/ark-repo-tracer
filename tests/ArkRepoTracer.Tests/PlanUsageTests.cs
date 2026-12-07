using System.Net;
using System.Text.Json;
using ArkRepoTracer.Controllers;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>A scripted GitHub API: answers by path and query, and keeps every request it was sent.</summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
    public List<HttpRequestMessage> Requests { get; } = [];
    public Action<HttpResponseMessage>? Headers { get; set; }

    public FakeGitHub On(string pathAndQuery, string json, int status = 200, Action<HttpResponseMessage>? headers = null)
    {
        _routes[pathAndQuery] = () =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            headers?.Invoke(response);
            return response;
        };
        return this;
    }

    public bool Asked(string pathStart) => Requests.Any(r => r.RequestUri!.PathAndQuery.StartsWith(pathStart, StringComparison.Ordinal));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        var key = request.RequestUri!.PathAndQuery;
        var response = _routes.TryGetValue(key, out var answer) ? answer()
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not Found"}""") };
        Headers?.Invoke(response);
        return Task.FromResult(response);
    }
}

public class PlanUsageTests
{
    private readonly TestClock _clock = new();   // 5 December 2026, 12:00 UTC: 108 hours into a 744-hour month

    private (PlanUsageService Service, FakeGitHub GitHub) Make(Action<FakeGitHub> routes, string hostToken = "")
    {
        var github = new FakeGitHub();
        routes(github);
        var gate = new HostGate(_clock, TimeSpan.Zero);
        var api = new ProviderClient(new HttpClient(github), Options.Create(new GitHubOptions { ApiToken = hostToken }), gate,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<ProviderClient>.Instance);
        return (new PlanUsageService(api, gate, NullLogger<PlanUsageService>.Instance), github);
    }

    private static RepoRef Repo(string path = "acme/app") => new RepoReferenceParser().Parse(path).Repo!;

    private const string PrivateRepo = """{"full_name":"acme/app","private":true,"visibility":"private","size":2048,"owner":{"login":"acme","type":"User"},"default_branch":"main"}""";
    private const string Me = """{"login":"acme","plan":{"name":"pro","space":976562499,"private_repos":9999,"collaborators":0},"disk_usage":12345}""";

    // 1,000 Linux minutes here and 100 macOS minutes elsewhere ($12.20 of Pro's $18), and 96 GB-hours of artifacts.
    private const string Bill = """
        {"usageItems":[
          {"date":"2026-12-01T00:00:00Z","product":"actions","sku":"actions_linux","quantity":1000,"unitType":"Minutes","pricePerUnit":0.006,"grossAmount":6.0,"discountAmount":6.0,"netAmount":0,"repositoryName":"acme/app"},
          {"date":"2026-12-02T00:00:00Z","product":"actions","sku":"actions_macos","quantity":100,"unitType":"Minutes","pricePerUnit":0.062,"grossAmount":6.2,"discountAmount":6.2,"netAmount":0,"repositoryName":"other"},
          {"date":"2026-12-02T00:00:00Z","product":"actions","sku":"actions_storage","quantity":96,"unitType":"GigabyteHours","pricePerUnit":0.0003,"grossAmount":0.03,"discountAmount":0.03,"netAmount":0,"repositoryName":"app"}
        ]}
        """;

    private const string Runs = """
        {"total_count":2,"workflow_runs":[
          {"name":"ci","status":"completed","conclusion":"success","created_at":"2026-12-03T10:00:00Z","run_started_at":"2026-12-03T10:00:00Z","updated_at":"2026-12-03T10:05:00Z"},
          {"name":"ci","status":"completed","conclusion":"failure","created_at":"2026-12-04T09:00:00Z","run_started_at":"2026-12-04T09:00:00Z","updated_at":"2026-12-04T09:03:00Z"}
        ]}
        """;

    private static void Everything(FakeGitHub g) => g
        .On("/repos/acme/app", PrivateRepo)
        .On("/user", Me)
        .On("/users/acme/settings/billing/usage?year=2026&month=12", Bill)
        .On("/repos/acme/app/actions/cache/usage", """{"full_name":"acme/app","active_caches_size_in_bytes":5368709120,"active_caches_count":12}""")
        .On("/repos/acme/app/actions/cache/storage-limit", """{"max_cache_size_gb":10}""")
        .On("/repos/acme/app/actions/artifacts?per_page=100&page=1", """{"total_count":3,"artifacts":[{"size_in_bytes":1048576,"expired":false},{"size_in_bytes":2097152,"expired":false},{"size_in_bytes":999,"expired":true}]}""")
        .On(UsageRig.RetentionPath, UsageRig.Retention90)
        .On("/repos/acme/app/actions/runs?per_page=100&exclude_pull_requests=true&created=%3E%3D2026-12-01", Runs);

    // ---------- the published allowances ----------

    [Theory]
    [InlineData("free", false, "free")]
    [InlineData("pro", false, "pro")]
    [InlineData("free", true, "free-org")]
    [InlineData("team", true, "team")]
    [InlineData("business", true, "team")]
    [InlineData("enterprise", true, "enterprise")]
    public void GitHubs_plan_names_map_to_the_published_plans(string name, bool organization, string key) =>
        Assert.Equal(key, GitHubPlans.FromApiName(name, organization)!.Key);

    [Fact]
    public void A_plan_name_that_does_not_fit_the_account_is_not_guessed()
    {
        Assert.Null(GitHubPlans.FromApiName("pro", organization: true));
        Assert.Null(GitHubPlans.FromApiName("team", organization: false));
        Assert.Null(GitHubPlans.FromApiName("something_new", organization: false));
    }

    [Fact]
    public void The_dollar_allowance_reads_as_the_minutes_people_count_in()
    {
        Assert.Equal(2000, GitHubPlans.Free.LinuxMinutes);
        Assert.Equal(3000, GitHubPlans.Pro.LinuxMinutes);
        Assert.Equal(50000, GitHubPlans.Enterprise.LinuxMinutes);
    }

    [Fact]
    public void A_picked_plan_is_only_one_the_account_could_be_on()
    {
        Assert.Same(GitHubPlans.Free, GitHubPlans.FromKey("free", organization: false));
        Assert.Same(GitHubPlans.Team, GitHubPlans.FromKey(" TEAM ", organization: true));
        Assert.Null(GitHubPlans.FromKey("team", organization: false));
        Assert.Null(GitHubPlans.FromKey("free", organization: true));   // an organization's free plan is "free-org"
        Assert.Null(GitHubPlans.FromKey(null, organization: false));
    }

    // ---------- what GitHub says is missing ----------

    [Fact]
    public void GitHubs_permission_header_is_told_in_the_words_of_its_token_page()
    {
        Assert.Equal("Plan: Read-only", PlanUsageService.Permissions("plan=read"));
        Assert.Equal("Pull Requests: Read-only + Contents: Read-only or Issues: Read-only + Contents: Read-only",
            PlanUsageService.Permissions("pull_requests=read,contents=read; issues=read,contents=read"));
    }

    [Fact]
    public void The_token_links_fill_in_githubs_forms_with_the_one_access_a_trace_reads_with()
    {
        var at = new DateTimeOffset(2026, 12, 6, 9, 30, 0, TimeSpan.Zero);

        var user = GitHubAccess.FineGrainedUrl(false, "acme", at).Split('?');
        Assert.Equal("https://github.com/settings/personal-access-tokens/new", user[0]);
        var mine = user[1].Split('&');
        Assert.Contains("contents=read", mine);      // the repository itself, when it is private
        Assert.Contains("plan=read", mine);
        Assert.Contains("actions=read", mine);
        Assert.Contains("expires_in=7", mine);
        Assert.Contains("name=" + Uri.EscapeDataString("ARK Repo Tracer 2026-12-06 09:30"), mine);
        Assert.DoesNotContain(mine, q => q.EndsWith("=write", StringComparison.Ordinal));
        // No resource owner: GitHub then takes the visitor's own account, the only owner it lists Plan under.
        Assert.DoesNotContain(mine, q => q.StartsWith("target_name=", StringComparison.Ordinal));

        var org = GitHubAccess.FineGrainedUrl(true, "acme corp", at).Split('?')[1].Split('&');
        Assert.Contains("target_name=acme%20corp", org);
        Assert.Contains("contents=read", org);
        Assert.Contains("organization_plan=read", org);
        Assert.Contains("organization_administration=read", org);
        Assert.Contains("actions=read", org);
        Assert.DoesNotContain("plan=read", org);

        // GitHub does not let a fine-grained token read packages: the classic form is the token that does.
        var classic = GitHubAccess.ClassicUrl(at).Split('?');
        Assert.Equal("https://github.com/settings/tokens/new", classic[0]);
        Assert.Contains("scopes=repo,read:org,user,read:packages", classic[1].Split('&'));
    }

    // ---------- without access ----------

    [Fact]
    public async Task A_repository_github_will_not_show_asks_for_the_access_its_owner_needs()
    {
        var (service, github) = Make(g => g.On("/users/acme", """{"login":"acme","type":"Organization"}"""));

        var outcome = await service.LookAsync(Repo(), null, "none", default);

        Assert.Equal("auth", outcome.Status);
        Assert.True(outcome.OwnerIsOrg);
        Assert.Equal("acme", outcome.Owner);
        Assert.Null(outcome.Snapshot);
        Assert.All(github.Requests, r => Assert.Null(r.Headers.Authorization));
    }

    [Fact]
    public async Task A_private_repository_seen_through_this_hosts_own_token_is_answered_as_one_github_would_not_show()
    {
        var hostToken = Fake.GitHubToken(3);
        const string Person = """{"login":"old-name","type":"User"}""";
        // GitHub follows a renamed owner: the host's token sees the repository, private, under its new owner.
        var (service, github) = Make(g => Everything(g.On("/repos/old-name/app", PrivateRepo).On("/users/old-name", Person)), hostToken);
        var (unseen, nothing) = Make(g => g.On("/users/old-name", Person), hostToken);

        var outcome = await service.LookAsync(Repo("old-name/app"), null, "none", default);
        var missing = await unseen.LookAsync(Repo("old-name/app"), null, "none", default);

        Assert.Equal("auth", outcome.Status);
        Assert.Null(outcome.Snapshot);
        Assert.Equal(missing, outcome);                                   // word for word what a repository GitHub hides gets
        Assert.Equal("old-name", outcome.Owner);                          // the owner as pasted, not the one the token saw
        Assert.Equal(nothing.Requests.Select(r => r.RequestUri!.PathAndQuery), github.Requests.Select(r => r.RequestUri!.PathAndQuery));
        Assert.DoesNotContain(github.Requests, r => r.RequestUri!.AbsolutePath == "/user");
    }

    [Fact]
    public async Task A_public_repository_shows_its_own_figures_and_locks_the_account()
    {
        var (service, github) = Make(g =>
        {
            Everything(g);
            g.On("/repos/acme/app", PrivateRepo.Replace("\"private\":true", "\"private\":false").Replace("\"visibility\":\"private\"", "\"visibility\":\"public\""));
        });

        var outcome = await service.LookAsync(Repo(), null, "none", default);

        var look = outcome.Snapshot!;
        Assert.False(look.Lent);
        Assert.NotNull(look.Cache);
        Assert.NotNull(look.Runs);
        Assert.Equal(AskState.Locked, look.Asks.Single(a => a.Key == "plan").State);
        Assert.Equal(PlanUsageService.NeedsPlan, look.Asks.Single(a => a.Key == "billing").Needs);
        Assert.False(github.Asked("/user"));
        Assert.False(github.Asked("/users/acme/settings/billing"));
        Assert.False(github.Asked("/repos/acme/app/actions/cache/storage-limit"));
        Assert.Null(look.Rate);                              // this host's allowance is not the visitor's business
    }

    [Fact]
    public async Task An_organizations_plan_and_bill_each_ask_for_their_own_permission()
    {
        var (service, _) = Make(g =>
        {
            Everything(g);
            g.On("/repos/acme/app", PrivateRepo.Replace("\"private\":true", "\"private\":false").Replace("\"visibility\":\"private\"", "\"visibility\":\"public\"")
                .Replace("\"type\":\"User\"", "\"type\":\"Organization\""));
        });

        var look = (await service.LookAsync(Repo(), null, "none", default)).Snapshot!;

        Assert.Equal(PlanUsageService.NeedsOrgPlan, look.Asks.Single(a => a.Key == "plan").Needs);
        Assert.Equal(PlanUsageService.NeedsOrgAdmin, look.Asks.Single(a => a.Key == "billing").Needs);
    }

    // ---------- with access ----------

    [Fact]
    public async Task With_a_token_the_plan_the_bill_and_the_repository_are_read_and_the_token_is_kept_nowhere()
    {
        var token = Fake.GitHubToken(11);
        var reset = _clock.Time.AddMinutes(40).ToUnixTimeSeconds().ToString();
        var (service, github) = Make(g =>
        {
            Everything(g);
            g.Headers = r =>
            {
                r.Headers.Add("x-ratelimit-limit", "5000");
                r.Headers.Add("x-ratelimit-remaining", "4990");
                r.Headers.Add("x-ratelimit-reset", reset);
                r.Headers.Add("X-OAuth-Scopes", "repo, user");
            };
        });

        var outcome = await service.LookAsync(Repo(), new RepoCredential(null, token), "token", default);

        Assert.Equal("ready", outcome.Status);
        var look = outcome.Snapshot!;
        Assert.All(look.Asks.Where(a => a.Key != "packages"), a => Assert.Equal(AskState.Got, a.State));
        // "repo, user" carries no read:packages: the packages are locked, and never asked for.
        var packages = look.Asks.Single(a => a.Key == "packages");
        Assert.Equal((AskState.Locked, "read:packages"), (packages.State, packages.Needs));
        Assert.False(github.Asked("/users/acme/packages"));
        Assert.Null(look.Packages);
        Assert.Equal("classic", look.TokenKind);
        Assert.Same(GitHubPlans.Pro, look.Plan!.Plan);
        Assert.Equal(3, look.Billing!.Lines.Count);
        Assert.Equal(5L * 1024 * 1024 * 1024, look.Cache!.Bytes);
        Assert.True(look.Cache.LimitRead);
        Assert.Equal((2, 3L * 1024 * 1024, 1), (look.Artifacts!.Live, look.Artifacts.LiveBytes, look.Artifacts.Expired));
        Assert.Equal((2, 1, 1, 8.0), (look.Runs!.Total, look.Runs.Succeeded, look.Runs.Failed, look.Runs.WallMinutes));
        Assert.Equal(1, look.Runs.Days.Single(d => d.Day == 3).Runs);
        Assert.Equal(4990, look.Rate!.Remaining);
        Assert.Equal("repo, user", look.Scopes);
        Assert.Equal(github.Requests.Count, look.Calls);

        Assert.All(github.Requests, r => Assert.Equal($"Bearer {token}", r.Headers.Authorization!.ToString()));
        Assert.All(github.Requests, r => Assert.Equal("api.github.com", r.RequestUri!.Host));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(look));
    }

    [Fact]
    public async Task A_refusal_names_the_permission_github_asked_for()
    {
        var (service, _) = Make(g =>
        {
            Everything(g);
            g.On("/users/acme/settings/billing/usage?year=2026&month=12", """{"message":"Resource not accessible by personal access token"}""", 403,
                r => r.Headers.Add("X-Accepted-GitHub-Permissions", "plan=read"));
        });

        var look = (await service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(4)), "token", default)).Snapshot!;

        var billing = look.Asks.Single(a => a.Key == "billing");
        Assert.Equal(AskState.Refused, billing.State);
        Assert.Equal("Plan: Read-only", billing.Needs);
        Assert.Contains("Resource not accessible", billing.Note);
        Assert.Null(look.Billing);
        Assert.Equal(AskState.Got, look.Asks.Single(a => a.Key == "plan").State);   // one refusal does not spoil the rest
    }

    [Fact]
    public async Task Someone_elses_token_does_not_ask_for_an_account_github_would_not_show_it()
    {
        var (service, github) = Make(g =>
        {
            Everything(g);
            g.On("/user", """{"login":"a-colleague","plan":{"name":"free"}}""");
        });

        var look = (await service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(5)), "token", default)).Snapshot!;

        Assert.Null(look.Plan);                               // a colleague's plan is not this account's
        Assert.Equal(AskState.NotOffered, look.Asks.Single(a => a.Key == "plan").State);
        Assert.Equal(AskState.NotOffered, look.Asks.Single(a => a.Key == "billing").State);
        Assert.False(github.Asked("/users/acme/settings/billing"));
        Assert.Equal("a-colleague", look.TokenLogin);
    }

    [Fact]
    public async Task An_organizations_plan_is_read_only_by_its_owners()
    {
        var (service, github) = Make(g =>
        {
            Everything(g);
            g.On("/repos/acme/app", PrivateRepo.Replace("\"type\":\"User\"", "\"type\":\"Organization\""));
            g.On("/orgs/acme", """{"login":"acme"}""");
            g.On("/organizations/acme/settings/billing/usage?year=2026&month=12", Bill);
        });

        var look = (await service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(6)), "token", default)).Snapshot!;

        var plan = look.Asks.Single(a => a.Key == "plan");
        Assert.Equal(AskState.Refused, plan.State);
        Assert.Equal(PlanUsageService.NeedsOrgPlan, plan.Needs);
        Assert.Contains("owners", plan.Note);
        Assert.NotNull(look.Billing);                         // a billing manager may read the bill without the plan
        Assert.False(github.Asked("/user"));
    }

    // ---------- reading the bill ----------

    [Fact]
    public void The_bill_is_added_up_per_product_and_sku_with_this_repositorys_part_beside_it()
    {
        using var doc = JsonDocument.Parse(Bill.Replace("\"other\"", "\"acme/app\"").Replace("\"quantity\":1000", "\"quantity\":400"));
        var bill = PlanUsageService.ReadBilling(doc.RootElement, 2026, 12, "acme/app");

        var linux = bill.Lines.Single(l => l.Sku == "actions_linux");
        Assert.Equal(400, linux.Quantity);
        Assert.Equal(400, linux.RepoQuantity);
        Assert.True(PlanUsageService.RepoMatches("app", "acme/app"));
        Assert.True(PlanUsageService.RepoMatches("ACME/App", "acme/app"));
        Assert.False(PlanUsageService.RepoMatches("other/app", "acme/app"));
        Assert.False(PlanUsageService.RepoMatches(null, "acme/app"));
    }

    // ---------- what it means ----------

    private UsageReading Read(Action<FakeGitHub>? change = null)
    {
        var (service, _) = Make(g => { Everything(g); change?.Invoke(g); });
        var look = service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(8)), "token", default).GetAwaiter().GetResult().Snapshot!;
        return new UsageReading(look);
    }

    [Fact]
    public void Running_ahead_of_the_month_is_a_warning_with_the_day_it_would_run_out()
    {
        var reading = Read();

        // $12.20 of $18 used 14.5% of the way through the month: at that pace it is gone on 7 December.
        var compute = reading.Account.Single(g => g.Key == "compute");
        Assert.Equal(Tone.Warn, compute.Tone);
        Assert.Equal("On pace to run out around 7 Dec", compute.Status);
        Assert.Equal(108.0 / 744, compute.Pace!.Value, 3);
        Assert.Equal("$12.20", compute.UsedText);
        Assert.Contains("of $18.00 included", compute.LimitText);
    }

    [Fact]
    public void Storage_is_the_average_kept_so_far_against_the_plan()
    {
        var storage = Read().Account.Single(g => g.Key == "storage");

        Assert.Equal(96.0 / 108, storage.Used!.Value, 3);     // 96 GB-hours over 108 hours
        Assert.Equal(1, storage.Limit);                        // GitHub Pro
        Assert.Equal(Tone.Warn, storage.Tone);
        Assert.Null(storage.Pace);                             // a level, not something spent over the month
    }

    [Fact]
    public void Anything_billed_is_over_whatever_the_bar_says()
    {
        var reading = Read(g => g.On("/users/acme/settings/billing/usage?year=2026&month=12",
            Bill.Replace("\"discountAmount\":6.2,\"netAmount\":0", "\"discountAmount\":5.0,\"netAmount\":1.2")));

        var compute = reading.Account.Single(g => g.Key == "compute");
        Assert.Equal(Tone.Bad, compute.Tone);
        Assert.StartsWith("Over the included amount: $1.20 billed", compute.Status);
        Assert.Equal(1.2m, reading.BilledSoFar);
        Assert.Equal(Tone.Bad, reading.VerdictTone);
    }

    [Fact]
    public void The_repositorys_part_of_the_month_and_the_verdict_add_up()
    {
        var reading = Read();

        Assert.Equal("49% of the account's", reading.Repository.Single(g => g.Key == "repo-compute").Status);
        Assert.Equal(Tone.Good, reading.Repository.Single(g => g.Key == "cache").Tone);
        Assert.StartsWith("2 things need attention: Actions compute (on pace to run out around 7 Dec)", reading.Verdict);
        Assert.Equal(27, reading.DaysLeft);                   // 5 to 31 December, today included
        Assert.Contains(reading.Runners, r => r.Family == "macOS" && r.Minutes == 100);
    }

    [Fact]
    public void The_token_meter_fills_with_what_was_used_and_says_what_is_left()
    {
        var (service, _) = Make(g =>
        {
            Everything(g);
            g.Headers = r => { r.Headers.Add("x-ratelimit-limit", "5000"); r.Headers.Add("x-ratelimit-remaining", "4000"); };
        });
        var reading = new UsageReading(service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(2)), "token", default).GetAwaiter().GetResult().Snapshot!);

        var token = reading.Token!;
        Assert.Equal(0.2, token.Fraction, 3);
        Assert.Equal("4,000", token.UsedText);
        Assert.Equal("of 5,000 left this hour", token.LimitText);
    }

    [Fact]
    public void Allowances_read_as_github_writes_them()
    {
        Assert.Equal("500 MB", UsageReading.Mb(GitHubPlans.Free.SharedStorageMb));
        Assert.Equal("1 GB", UsageReading.Mb(GitHubPlans.Pro.SharedStorageMb));
        Assert.Equal("50 GB", UsageReading.Mb(GitHubPlans.Enterprise.SharedStorageMb));
    }

    [Fact]
    public void A_locked_meter_says_what_to_grant()
    {
        var (service, _) = Make(g =>
        {
            Everything(g);
            g.On("/repos/acme/app", PrivateRepo.Replace("\"private\":true", "\"private\":false"));
        });
        var reading = new UsageReading(service.LookAsync(Repo(), null, "none", default).GetAwaiter().GetResult().Snapshot!);

        var compute = reading.Account.Single(g => g.Key == "compute");
        Assert.Equal(Tone.Locked, compute.Tone);
        Assert.Equal(PlanUsageService.NeedsPlan, compute.Needs);
        Assert.Equal(Tone.Locked, reading.VerdictTone);
        Assert.Contains("Lend read access", reading.Verdict);
    }

    private UsageSnapshot PublicLook(string ownerType = "User")
    {
        var (service, _) = Make(g =>
        {
            Everything(g);
            g.On("/repos/acme/app", PrivateRepo.Replace("\"private\":true", "\"private\":false").Replace("\"visibility\":\"private\"", "\"visibility\":\"public\"")
                .Replace("\"type\":\"User\"", $"\"type\":\"{ownerType}\""));
        });
        return service.LookAsync(Repo(), null, "none", default).GetAwaiter().GetResult().Snapshot!;
    }

    [Fact]
    public void Without_the_plan_a_picked_one_gives_every_meter_its_limit()
    {
        var look = PublicLook();

        var unpicked = new UsageReading(look);
        Assert.True(unpicked.CanPick);
        Assert.Null(unpicked.Account.Single(g => g.Key == "compute").Limit);

        var reading = new UsageReading(look, GitHubPlans.Free);
        Assert.Same(GitHubPlans.Free, reading.Plan);
        Assert.Equal("GitHub Free (your pick)", reading.PlanName);
        var compute = reading.Account.Single(g => g.Key == "compute");
        Assert.Equal(12.0, compute.Limit!.Value);
        Assert.Contains("of $12.00 included", compute.LimitText);
        Assert.Equal(Tone.Locked, compute.Tone);                // the limit is known; what was used still needs access
        Assert.Equal(500.0 / 1024, reading.Repository.Single(g => g.Key == "artifacts").Limit!.Value, 6);
        Assert.Contains("against what GitHub Free includes", reading.Verdict);
    }

    [Fact]
    public void A_pick_never_overrides_the_plan_github_named_and_fits_only_its_kind_of_account()
    {
        var named = new UsageReading(Read().Snapshot, GitHubPlans.Free);   // GitHub said Pro
        Assert.False(named.CanPick);
        Assert.Null(named.Picked);
        Assert.Same(GitHubPlans.Pro, named.Plan);
        Assert.Equal("GitHub Pro", named.PlanName);

        Assert.Null(new UsageReading(PublicLook(), GitHubPlans.Team).Picked);                  // a person cannot be on Team
        Assert.Same(GitHubPlans.Team, new UsageReading(PublicLook("Organization"), GitHubPlans.Team).Picked);
    }

    // ---------- keeping a look ----------

    [Fact]
    public async Task A_look_opens_only_for_the_browser_that_asked_for_it()
    {
        var (service, _) = Make(Everything);
        var look = (await service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(9)), "token", default)).Snapshot!;
        var looks = new UsageLooks(new MemoryCache(new MemoryCacheOptions()));
        looks.Put(look);

        Assert.Same(look, looks.Get(look.Id, [look.OwnerKey]));
        Assert.Null(looks.Get(look.Id, []));
        Assert.Null(looks.Get(look.Id, [look.Id]));
        Assert.Null(looks.Get("../" + look.Id, [look.OwnerKey]));
        Assert.Matches("^[a-f0-9]{32}$", look.Id);
        Assert.NotEqual(look.Id, look.OwnerKey);
    }

    // ---------- the one-time approval ----------

    private sealed class Capture : HttpMessageHandler
    {
        public string Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"device_code":"dc","user_code":"AAAA-BBBB","verification_uri":"https://github.com/login/device","interval":5,"expires_in":900}"""),
            };
        }
    }

    [Fact]
    public async Task The_approval_asks_github_for_the_one_access_and_nothing_a_page_could_add()
    {
        var capture = new Capture();
        var flow = new GitHubDeviceFlow(new HttpClient(capture), Options.Create(new GitHubOptions { DeviceFlowClientId = "client-id-for-tests" }),
            new MemoryCache(new MemoryCacheOptions()));

        await flow.StartAsync(default);

        Assert.Contains("scope=repo+user+read%3Aorg+read%3Apackages", capture.Body.Split('&'));
    }

    [Fact]
    public async Task A_report_page_finds_the_newest_look_its_own_browser_holds_for_that_repository_and_no_other()
    {
        var (service, _) = Make(Everything);
        var looks = new UsageLooks(new MemoryCache(new MemoryCacheOptions()));
        var mineKey = GitHubGrants.NewHandle();
        var look = (await service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(9)), "token", default, mineKey)).Snapshot!;
        looks.Put(look);

        Assert.Equal(mineKey, look.OwnerKey);                                   // the key chosen when the trace was queued
        Assert.Same(look, looks.Newest("acme/app", [mineKey]));
        Assert.Same(look, looks.Newest("ACME/App", ["0123456789abcdef0123456789abcdef", mineKey]));   // letter case aside
        Assert.Null(looks.Newest("acme/app", []));                             // another browser holds no key
        Assert.Null(looks.Newest("acme/app", [GitHubGrants.NewHandle()]));
        Assert.Null(looks.Newest("acme/other", [mineKey]));                    // another repository's report shows nothing of it
        Assert.Null(looks.Newest("acme/app", ["../" + mineKey]));
    }

    [Fact]
    public async Task Plan_health_reads_the_same_bill_as_the_meters_and_says_nothing_without_it()
    {
        var (service, _) = Make(Everything);
        var lent = (await service.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(21)), "token", default)).Snapshot!;
        var reading = new UsageReading(lent);
        var inputs = reading.HealthInputs();

        Assert.True(inputs.BillRead);
        Assert.Equal(12.2m, inputs.ComputeUsd);                                  // $6.00 Linux + $6.20 macOS, of Pro's $18
        Assert.Equal(18m, inputs.ComputeIncludedUsd);
        Assert.Equal(0m, inputs.BilledUsd);
        Assert.Equal(96 / 108.0, inputs.SharedStorageGb!.Value, 3);              // 96 GB-hours over 108 hours of the month
        Assert.NotNull(reading.Health.Status);
        Assert.Null(inputs.PrivatePackages);
        Assert.Equal("the packages were not read", inputs.Reasons["PrivatePackages"]);

        var (anonymous, _) = Make(g => g.On("/repos/acme/app", """{"full_name":"acme/app","private":false,"visibility":"public","owner":{"login":"acme","type":"User"}}"""));
        var none = new UsageReading((await anonymous.LookAsync(Repo(), null, "none", default)).Snapshot!);

        Assert.False(none.HealthInputs().BillRead);
        Assert.Null(none.Health.Status);                                         // nothing worked out from the repository's own meters
        Assert.Equal("needs access", none.HealthInputs().Reasons["BilledUsd"]);
        Assert.StartsWith(ArkRepoTracer.Analysis.PlanHealth.NotAvailable, none.Health.Verdict);
    }
}
