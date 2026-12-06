using System.Net;
using System.Net.Http.Headers;
using ArkRepoTracer.Controllers;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>
/// One access serves a trace and a look at plan and usage. These are the ways that could go wrong: a wiped credential
/// quietly becoming this host's token, one approval spent twice, a look outliving its report or the browser that
/// asked, a visitor's rate limit stopping everyone, a return address leading anywhere but a report.
/// </summary>
public class AccessHardeningTests
{
    private readonly TestClock _clock = new();

    private (ProviderClient Api, FakeGitHub GitHub, IMemoryCache Cache) Api(Action<FakeGitHub> routes, string hostToken)
    {
        var github = new FakeGitHub();
        routes(github);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var api = new ProviderClient(new HttpClient(github), Options.Create(new GitHubOptions { ApiToken = hostToken }), new HostGate(_clock, TimeSpan.Zero),
            cache, NullLogger<ProviderClient>.Instance);
        return (api, github, cache);
    }

    private static RepoRef Repo(string path = "acme/app") => new RepoReferenceParser().Parse(path).Repo!;

    // ---------- CI runs: an answer with none is told apart from no answer ----------

    [Fact]
    public async Task Ci_that_github_answers_with_no_runs_is_told_apart_from_no_answer()
    {
        var (api, _, _) = Api(g => g.On("/repos/acme/app/actions/runs?per_page=100&exclude_pull_requests=true", """{"total_count":0,"workflow_runs":[]}"""), Fake.GitHubToken(1));
        var (silent, _, _) = Api(_ => { }, Fake.GitHubToken(1));

        var none = await api.GetCiRunsAsync(Repo(), null, default);
        Assert.NotNull(none);
        Assert.False(none.RunsAvailable);
        Assert.Equal("GitHub reports no completed workflow runs", none.Unread);
        Assert.Null(await silent.GetCiRunsAsync(Repo(), null, default));      // a 404: no answer, and nothing claimed
    }

    [Fact]
    public async Task Runs_none_of_which_passed_or_failed_leave_the_success_rate_unknown_not_zero()
    {
        // Six pushes whose runs were all skipped or waiting for approval: nothing says how often the pipeline fails.
        var runs = string.Join(",", Enumerable.Range(1, 6).Select(i =>
            $$"""{"id":{{i}},"name":"ci","status":"completed","event":"push","conclusion":"{{(i % 2 == 0 ? "skipped" : "action_required")}}"}"""));
        var (api, _, _) = Api(g => g.On("/repos/acme/app/actions/runs?per_page=100&exclude_pull_requests=true", $$"""{"total_count":6,"workflow_runs":[{{runs}}]}"""), Fake.GitHubToken(1));

        var ci = await api.GetCiRunsAsync(Repo(), null, default);

        Assert.NotNull(ci);
        Assert.False(ci.RunsAvailable);
        Assert.Equal(0, ci.SuccessPct);
        Assert.Contains("none of which passed or failed", ci.Unread);
    }

    // ---------- a wiped credential never becomes this host's token ----------

    [Fact]
    public async Task A_wiped_credential_stops_every_call_and_never_falls_back_to_this_hosts_token()
    {
        var (api, github, _) = Api(g => g.On("/user", """{"login":"the-host"}""").On("/repos/acme/app", """{"full_name":"acme/app","private":false}"""), Fake.GitHubToken(1));
        var gone = new RepoCredential(null, Fake.GitHubToken(2));
        gone.Wipe();

        var answer = await api.GitHubAsync("/user", gone, default);
        var meta = await api.GetMetaAsync(Repo(), gone, default);
        var runs = await api.GetCiRunsAsync(Repo(), gone, default);
        var id = await api.ResolveGitHubIdAsync(42, gone, default);

        Assert.Equal(ApiAnswer.NotAsked, answer.Status);
        Assert.Null(meta);
        Assert.Null(runs);
        Assert.Null(id);
        Assert.Empty(github.Requests);                                   // not one call, with any token
    }

    [Fact]
    public async Task A_look_with_a_wiped_credential_asks_github_nothing_and_shows_nothing_of_this_hosts_account()
    {
        var (api, github, _) = Api(g => g.On("/repos/acme/app", """{"full_name":"acme/app","private":true,"owner":{"login":"acme","type":"User"}}""")
            .On("/user", """{"login":"acme","plan":{"name":"pro"}}"""), Fake.GitHubToken(3));
        var usage = new PlanUsageService(api, new HostGate(_clock, TimeSpan.Zero), NullLogger<PlanUsageService>.Instance);
        var gone = new RepoCredential(null, Fake.GitHubToken(4));
        gone.Wipe();

        var outcome = await usage.LookAsync(Repo(), gone, "device", default);

        Assert.NotEqual("ready", outcome.Status);
        Assert.Null(outcome.Snapshot);
        Assert.Empty(github.Requests);
    }

    [Fact]
    public async Task A_repository_id_is_not_named_when_only_this_hosts_token_could_see_it()
    {
        var (api, _, _) = Api(g => g.On("/repositories/42", """{"full_name":"acme/secret","private":true}""")
            .On("/repositories/43", """{"full_name":"acme/open","private":false}"""), Fake.GitHubToken(5));

        Assert.Null(await api.ResolveGitHubIdAsync(42, null, default));
        Assert.Equal("acme/open", (await api.ResolveGitHubIdAsync(43, null, default))!.Path);
        Assert.Equal("acme/secret", (await api.ResolveGitHubIdAsync(42, new RepoCredential(null, Fake.GitHubToken(6)), default))!.Path);
    }

    [Fact]
    public void A_copy_of_a_credential_is_wiped_on_its_own()
    {
        var lent = new RepoCredential("me", Fake.GitHubToken(7));
        var copy = lent.Copy()!;

        copy.Wipe();

        Assert.True(copy.IsWiped);
        Assert.False(lent.IsWiped);
        Assert.Equal("me", copy.Username);
        lent.Wipe();
        Assert.Null(lent.Copy());
        Assert.False(lent.TryGetSecret(out _));
    }

    // ---------- a token is revoked at GitHub once its last holder is done ----------

    [Fact]
    public void A_leased_secret_is_handed_over_once_and_only_when_every_copy_is_wiped()
    {
        var revoked = new List<string>();
        var token = Fake.GitHubToken(11);
        var lent = new RepoCredential(null, token, new CredentialLease(revoked.Add));
        var forTheLook = lent.Copy()!;
        var another = lent.Copy()!;

        lent.Wipe();
        lent.Wipe();                                             // twice is once
        forTheLook.Wipe();
        Assert.Empty(revoked);                                   // one holder is still using it
        another.Wipe();

        Assert.Equal([token], revoked);
        Assert.True(lent.Revokes);
        Assert.False(new RepoCredential(null, token).Revokes);
    }

    private (GitHubTokenRevoker Revoker, FakeGitHub GitHub) Revoker(string clientId = "Iv1.app", string secret = "app-secret", string deviceId = "")
    {
        var github = new FakeGitHub();
        github.On($"/applications/{clientId}/token", "", 204);
        var options = Options.Create(new GitHubOptions { ClientId = clientId, ClientSecret = secret, DeviceFlowClientId = deviceId });
        return (new GitHubTokenRevoker(new HttpClient(github), options, NullLogger<GitHubTokenRevoker>.Instance), github);
    }

    /// <summary>Answers 204 and keeps each request with its body, read before the caller disposes it.</summary>
    private sealed class Capture : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task A_token_is_revoked_with_the_apps_own_secret_on_api_github_com_and_nowhere_else()
    {
        var capture = new Capture();
        var revoker = new GitHubTokenRevoker(new HttpClient(capture), Options.Create(new GitHubOptions { ClientId = "Iv1.app", ClientSecret = "app-secret" }),
            NullLogger<GitHubTokenRevoker>.Instance);
        var token = Fake.GitHubToken(12);

        Assert.True(await revoker.RevokeAsync(token));

        var (request, body) = Assert.Single(capture.Sent);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("https://api.github.com/applications/Iv1.app/token", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("Iv1.app:app-secret", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
        Assert.Equal($$"""{"access_token":"{{token}}"}""", body);
    }

    [Fact]
    public void Only_a_token_of_the_app_whose_secret_this_host_holds_can_be_revoked()
    {
        Assert.True(Revoker().Revoker.CanRevoke("Iv1.app"));
        Assert.False(Revoker().Revoker.CanRevoke("Iv1.other-app"));                 // a typed-code app of its own
        Assert.False(Revoker(secret: "").Revoker.CanRevoke("Iv1.app"));             // no secret: GitHub would refuse
        Assert.Null(Revoker(secret: "").Revoker.Lease("Iv1.app"));
    }

    [Fact]
    public async Task An_approval_nobody_used_is_wiped_and_revoked_when_it_expires()
    {
        var (revoker, github) = Revoker();
        var cache = new MemoryCache(new MemoryCacheOptions { Clock = new SystemClockAdapter(_clock), ExpirationScanFrequency = TimeSpan.Zero });
        var grants = new GitHubGrants(cache, revoker);
        var handle = GitHubGrants.NewHandle();
        grants.Put(handle, new RepoCredential(null, Fake.GitHubToken(13)), clientId: "Iv1.app");
        Assert.True(grants.Peek(handle)!.Revokes);

        _clock.Advance(GitHubGrants.Keep + TimeSpan.FromSeconds(1));
        Assert.Null(grants.Peek(handle));                       // the look finds it expired, which evicts it

        // The cache tells of an eviction a moment later, on another thread.
        for (var i = 0; i < 100 && github.Requests.Count == 0; i++) await Task.Delay(20);
        Assert.Single(github.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_taken_approval_is_revoked_only_after_the_trace_and_the_look_have_both_let_go()
    {
        var (revoker, github) = Revoker();
        var grants = new GitHubGrants(new MemoryCache(new MemoryCacheOptions()), revoker);
        var handle = GitHubGrants.NewHandle();
        grants.Put(handle, new RepoCredential(null, Fake.GitHubToken(14)), clientId: "Iv1.app");

        var forGit = grants.Take(handle)!;
        var forTheLook = forGit.Copy()!;
        forTheLook.Wipe();                                      // the look ends first…
        await Task.Delay(50);
        Assert.Empty(github.Requests);                          // …git still needs it
        forGit.Wipe();
        for (var i = 0; i < 100 && github.Requests.Count == 0; i++) await Task.Delay(20);
        Assert.Single(github.Requests);
    }

    // ---------- one approval, one use ----------

    [Fact]
    public async Task One_approval_carried_by_two_requests_at_once_is_spent_exactly_once()
    {
        var grants = new GitHubGrants(new MemoryCache(new MemoryCacheOptions()));
        var intake = new RepoIntake(new RepoReferenceParser(), grants);
        var handle = GitHubGrants.NewHandle();
        var token = new RepoCredential(null, Fake.GitHubToken(8));
        grants.Put(handle, token);

        // Both requests open with the approval (a turned-away visitor may still retry with it)…
        var opened = Enumerable.Range(0, 16)
            .Select(n => intake.Open(new StartRequest { Purpose = "trace", Input = "acme/app", Grant = handle }, out _)!)
            .ToList();
        Assert.All(opened, i => Assert.Same(token, i.Credential));

        // …but only one of them gets to spend it.
        var spent = await Task.WhenAll(opened.Select(i => Task.Run(i.Spend)));
        Assert.Single(spent, won => won);
        Assert.Null(grants.Peek(handle));
    }

    [Fact]
    public void A_credential_typed_or_pasted_has_nothing_to_spend()
    {
        var intake = new RepoIntake(new RepoReferenceParser(), new GitHubGrants(new MemoryCache(new MemoryCacheOptions())));
        var typed = intake.Open(new StartRequest { Purpose = "trace", Input = "acme/app", Token = Fake.GitHubToken(9) }, out _)!;

        Assert.True(typed.Spend());
        Assert.True(typed.Spend());
    }

    // ---------- a look lives beside its report, for its browser, and no longer ----------

    private static UsageSnapshot Look(string owner, DateTimeOffset at) => new()
    {
        Id = GitHubGrants.NewHandle(),
        OwnerKey = owner,
        Repo = Repo(),
        At = at,
        Access = "none",
        Facts = new RepoFacts("acme/app", false, "public", false, false, 1, "acme", false, "main"),
        Asks = [],
    };

    [Fact]
    public void A_look_is_kept_a_quarter_of_an_hour_after_its_report_is_ready_but_never_past_the_hour()
    {
        var looks = new UsageLooks(new MemoryCache(new MemoryCacheOptions { Clock = new SystemClockAdapter(_clock) }), _clock);
        var owner = GitHubGrants.NewHandle();
        var look = Look(owner, _clock.GetUtcNow());
        looks.Put(look);
        Assert.Equal(_clock.GetUtcNow() + UsageLooks.Keep, looks.Until(look.Id));

        // A long trace: the report is ready 40 minutes after the look. It is kept 15 minutes from then…
        _clock.Advance(TimeSpan.FromMinutes(14));
        looks.Touch(look.Id);
        Assert.Equal(_clock.GetUtcNow() + UsageLooks.Keep, looks.Until(look.Id));
        _clock.Advance(TimeSpan.FromMinutes(14));
        looks.Touch(look.Id);
        _clock.Advance(TimeSpan.FromMinutes(14));
        looks.Touch(look.Id);
        Assert.NotNull(looks.Get(look.Id, [owner]));

        // …and never past an hour after GitHub was asked.
        _clock.Advance(TimeSpan.FromMinutes(14));
        looks.Touch(look.Id);
        Assert.Equal(look.At + UsageLooks.MaxKeep, looks.Until(look.Id));       // put at the moment it was read
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(looks.Get(look.Id, [owner]));
    }

    [Fact]
    public void A_look_is_forgotten_at_once_when_its_own_browser_asks_and_only_then()
    {
        var looks = new UsageLooks(new MemoryCache(new MemoryCacheOptions()));
        var owner = GitHubGrants.NewHandle();
        var look = Look(owner, DateTimeOffset.UtcNow);
        looks.Put(look);

        Assert.False(looks.Forget(look.Id, [GitHubGrants.NewHandle()]));   // another browser cannot
        Assert.NotNull(looks.Get(look.Id, [owner]));
        Assert.True(looks.Forget(look.Id, [owner]));
        Assert.Null(looks.Get(look.Id, [owner]));
        Assert.Null(looks.Newest("acme/app", [owner]));
    }

    // ---------- a visitor's rate limit stops that visitor, not everyone ----------

    private static HttpResponseMessage Answer(int status, Action<HttpResponseHeaders>? headers = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        headers?.Invoke(response.Headers);
        return response;
    }

    [Fact]
    public void A_visitors_token_turned_away_for_asking_too_often_does_not_rest_the_lane_for_everyone()
    {
        var gate = new HostGate(_clock, TimeSpan.Zero);

        gate.Observe("api.github.com", own: false, Answer(429, h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5))));
        gate.Observe("api.github.com", own: false, Answer(403), saysRateLimit: true);
        Assert.Null(gate.Resting("api.github.com"));

        // GitHub itself struggling is everyone's business.
        gate.Observe("api.github.com", own: false, Answer(503, h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1))));
        Assert.NotNull(gate.Resting("api.github.com"));
    }

    [Fact]
    public async Task A_look_asks_nothing_more_once_github_says_the_token_asks_too_often()
    {
        var (api, github, _) = Api(g =>
        {
            g.On("/repos/acme/app", """{"full_name":"acme/app","private":false,"visibility":"public","owner":{"login":"acme","type":"User"}}""");
            g.On("/user", """{"message":"API rate limit exceeded for user."}""", 403);
        }, "");
        var usage = new PlanUsageService(api, new HostGate(_clock, TimeSpan.Zero), NullLogger<PlanUsageService>.Instance);

        var outcome = await usage.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(10)), "token", default);

        Assert.Equal("ready", outcome.Status);
        Assert.Equal(2, github.Requests.Count);                          // the repository, then /user turned away: nothing after
        Assert.All(outcome.Snapshot!.Asks.Where(a => a.Key is "cache" or "artifacts" or "runs"), a => Assert.Equal(AskState.Skipped, a.State));
    }

    [Fact]
    public async Task A_look_without_access_leaves_the_last_of_this_hosts_allowance_for_the_traces()
    {
        var (api, github, _) = Api(g => g.On("/repos/acme/app", """{"full_name":"acme/app","private":false,"visibility":"public","owner":{"login":"acme","type":"User"}}""",
            headers: r => { r.Headers.Add("x-ratelimit-remaining", "3"); r.Headers.Add("x-ratelimit-reset", _clock.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds().ToString()); }), "");
        var gate = new HostGate(_clock, TimeSpan.Zero);
        // The service's own gate is the one the provider observes through; build both on it.
        var provider = new ProviderClient(new HttpClient(github), Options.Create(new GitHubOptions()), gate, new MemoryCache(new MemoryCacheOptions()), NullLogger<ProviderClient>.Instance);
        var usage = new PlanUsageService(provider, gate, NullLogger<PlanUsageService>.Instance);

        var outcome = await usage.LookAsync(Repo(), null, "none", default);

        Assert.Equal("ready", outcome.Status);
        Assert.Single(github.Requests);                                  // the repository; then 3 left is under the reserve
        Assert.Equal(3, gate.OwnRemaining("api.github.com"));
        Assert.All(outcome.Snapshot!.Asks.Where(a => a.Key is "cache" or "artifacts" or "runs"), a => Assert.Equal(AskState.Skipped, a.State));

        // With access lent, the visitor's own allowance is the one spent: the reserve does not apply.
        github.Requests.Clear();
        await usage.LookAsync(Repo(), new RepoCredential(null, Fake.GitHubToken(15)), "token", default);
        Assert.True(github.Requests.Count > 1);
    }

    // ---------- a return address leads back to a report, and nowhere else ----------

    [Theory]
    [InlineData("/github/acme/app/report/20261205-083551-82106/report.html", "/github/acme/app/report/20261205-083551-82106/report.html")]
    [InlineData("/github/acme/app/report/20261205-083551-82106/report.html?x=1#usage", "/github/acme/app/report/20261205-083551-82106/report.html")]
    [InlineData("/private/0123456789abcdef0123456789abcdef/report/20261205-083551-82106/report.html", "/private/0123456789abcdef0123456789abcdef/report/20261205-083551-82106/report.html")]
    [InlineData("/console", null)]
    [InlineData("/auth/github/start", null)]
    [InlineData("https://evil.example/report.html", null)]
    [InlineData("//evil.example/report.html", null)]
    [InlineData("/\\evil.example/report.html", null)]
    [InlineData("/github/../console/report.html", null)]
    [InlineData("", null)]
    public void Only_a_report_page_of_this_host_is_a_place_to_come_back_to(string back, string? expected)
    {
        var url = new UrlHelper(new ActionContext(new Microsoft.AspNetCore.Http.DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        Assert.Equal(expected, ReturnPath.Clean(url, back));
    }
}

/// <summary>The memory cache's clock, driven by the test's.</summary>
internal sealed class SystemClockAdapter(TimeProvider time) : Microsoft.Extensions.Internal.ISystemClock
{
    public DateTimeOffset UtcNow => time.GetUtcNow();
}
