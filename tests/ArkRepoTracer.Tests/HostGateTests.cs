using System.Net;
using System.Net.Http.Headers;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>A clock the tests move by hand.</summary>
internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Time { get; set; } = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Time;
    public void Advance(TimeSpan by) => Time += by;
}

public class HostGateTests
{
    private const string Host = "api.github.com";
    private readonly TestClock _clock = new();

    private HostGate Gate(int clones = 1) => new(_clock, TimeSpan.Zero, clones);

    private static HttpResponseMessage Answer(int status, Action<HttpResponseHeaders>? headers = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        headers?.Invoke(response.Headers);
        return response;
    }

    [Fact]
    public async Task A_host_that_says_retry_after_is_left_alone_for_that_long()
    {
        var gate = Gate();
        using (var turn = await gate.CallAsync(Host, own: true, default))
        {
            Assert.NotNull(turn);
            gate.Observe(Host, own: true, Answer(429, h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7))));
        }

        Assert.Equal(_clock.Time.AddMinutes(7), gate.Resting(Host));
        Assert.Null(await gate.CallAsync(Host, own: true, default));
        Assert.Null(await gate.CallAsync(Host, own: false, default));   // a visitor's token does not buy a way round it

        _clock.Advance(TimeSpan.FromMinutes(7.1));
        Assert.Null(gate.Resting(Host));
        using var again = await gate.CallAsync(Host, own: true, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(again);
    }

    [Fact]
    public void A_spent_allowance_stops_this_hosts_own_calls_until_it_is_renewed()
    {
        var gate = Gate();
        var reset = _clock.Time.AddMinutes(23);

        gate.Observe(Host, own: true, Answer(403, h =>
        {
            h.Add("x-ratelimit-remaining", "0");
            h.Add("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString());
        }));

        Assert.Equal(reset, gate.Resting(Host, own: true));
        // The allowance belongs to one identity: a visitor's own token still has its own, and git is not affected.
        Assert.Null(gate.Resting(Host, own: false));
    }

    [Fact]
    public void A_visitors_spent_token_does_not_stop_anyone_else()
    {
        var gate = Gate();

        gate.Observe(Host, own: false, Answer(403, h => h.Add("x-ratelimit-remaining", "0")));

        Assert.Null(gate.Resting(Host, own: true));
        Assert.Null(gate.Resting(Host, own: false));
    }

    [Fact]
    public void The_last_allowed_call_is_also_the_signal_to_stop()
    {
        var gate = Gate();

        gate.Observe(Host, own: true, Answer(200, h => { h.Add("x-ratelimit-remaining", "0"); h.Add("x-ratelimit-reset", _clock.Time.AddMinutes(5).ToUnixTimeSeconds().ToString()); }));

        Assert.NotNull(gate.Resting(Host, own: true));
    }

    [Fact]
    public void A_secondary_limit_without_a_time_gets_a_minute_and_each_repeat_doubles_it()
    {
        var gate = Gate();

        gate.Observe(Host, own: true, Answer(403), saysRateLimit: true);
        Assert.Equal(_clock.Time.AddMinutes(1), gate.Resting(Host));

        _clock.Advance(TimeSpan.FromMinutes(2));
        gate.Observe(Host, own: true, Answer(403), saysRateLimit: true);
        Assert.Equal(_clock.Time.AddMinutes(2), gate.Resting(Host));

        _clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(_clock.Time.AddMinutes(4), gate.SlowDown(Host));

        // An answer that goes through clears the count.
        _clock.Advance(TimeSpan.FromMinutes(5));
        gate.Observe(Host, own: true, Answer(200));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(_clock.Time.AddMinutes(1), gate.SlowDown(Host));
    }

    [Fact]
    public void A_host_is_never_left_alone_for_more_than_an_hour_at_a_time()
    {
        var gate = Gate();

        gate.Observe(Host, own: true, Answer(429, h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromDays(3))));

        Assert.Equal(_clock.Time + HostGate.MaxRest, gate.Resting(Host));
    }

    [Fact]
    public void A_plain_refusal_is_not_a_request_for_room()
    {
        var gate = Gate();

        gate.Observe(Host, own: true, Answer(403));   // a private repository
        gate.Observe(Host, own: true, Answer(404));
        gate.Observe(Host, own: true, Answer(500));

        Assert.Null(gate.Resting(Host, own: true));
    }

    [Fact]
    public async Task Calls_to_one_host_go_one_at_a_time()
    {
        var gate = Gate();
        var first = await gate.CallAsync(Host, own: true, default);

        var second = gate.CallAsync(Host, own: true, default);
        using var elsewhere = await gate.CallAsync("gitlab.com", own: true, default).WaitAsync(TimeSpan.FromSeconds(5));   // another host has its own lane
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        Assert.NotNull(elsewhere);

        // A caller with little patience goes without, rather than joining a long line.
        Assert.Null(await gate.CallAsync(Host, own: true, default, patience: TimeSpan.FromMilliseconds(30)));

        first!.Dispose();
        using var next = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(next);
    }

    [Fact]
    public async Task Calls_to_one_host_keep_a_pause_between_them()
    {
        var gate = new HostGate(TimeProvider.System, TimeSpan.FromMilliseconds(300));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        (await gate.CallAsync(Host, own: true, default))!.Dispose();
        (await gate.CallAsync(Host, own: true, default))!.Dispose();

        Assert.True(clock.ElapsedMilliseconds >= 280, $"the second call left after {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Only_so_many_clones_run_against_one_host()
    {
        var gate = Gate(clones: 1);
        Assert.False(gate.CloneWouldWait("github.com"));
        var first = await gate.CloneAsync("github.com", default);

        Assert.True(gate.CloneWouldWait("github.com"));
        Assert.False(gate.CloneWouldWait("gitlab.com"));
        var second = gate.CloneAsync("github.com", default);
        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose();   // releasing twice gives back one berth, not two
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.False(gate.CloneWouldWait("github.com"));
    }

    [Fact]
    public async Task The_same_question_within_moments_is_asked_once()
    {
        var gate = Gate();
        var asked = 0;
        var release = new TaskCompletionSource<string>();
        Task<string> Ask() { Interlocked.Increment(ref asked); return release.Task; }

        var a = gate.OnceAsync("probe:x", TimeSpan.FromSeconds(60), Ask);
        var b = gate.OnceAsync("probe:x", TimeSpan.FromSeconds(60), Ask);
        release.SetResult("public");

        Assert.Equal(("public", "public"), (await a, await b));
        Assert.Equal("public", await gate.OnceAsync("probe:x", TimeSpan.FromSeconds(60), Ask));   // still within the minute
        Assert.Equal(1, asked);

        _clock.Advance(TimeSpan.FromSeconds(61));
        await gate.OnceAsync("probe:x", TimeSpan.FromSeconds(60), Ask);
        Assert.Equal(2, asked);
        await gate.OnceAsync("probe:y", TimeSpan.FromSeconds(60), Ask);
        Assert.Equal(3, asked);
    }

    [Fact]
    public async Task An_answer_not_worth_keeping_and_a_failure_are_asked_again()
    {
        var gate = Gate();
        var asked = 0;

        await gate.OnceAsync("k", TimeSpan.FromMinutes(1), () => Task.FromResult(++asked), keepIf: _ => false);
        await gate.OnceAsync("k", TimeSpan.FromMinutes(1), () => Task.FromResult(++asked), keepIf: _ => false);
        Assert.Equal(2, asked);

        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.OnceAsync<int>("f", TimeSpan.FromMinutes(1), () => throw new InvalidOperationException()));
        Assert.Equal(7, await gate.OnceAsync("f", TimeSpan.FromMinutes(1), () => Task.FromResult(7)));
    }

    [Fact]
    public async Task One_caller_leaving_does_not_take_the_answer_from_the_others()
    {
        var gate = Gate();
        var release = new TaskCompletionSource<int>();
        using var leaving = new CancellationTokenSource();

        var first = gate.OnceAsync("k", TimeSpan.FromMinutes(1), () => release.Task, ct: leaving.Token);
        var second = gate.OnceAsync("k", TimeSpan.FromMinutes(1), () => release.Task);
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult(5);

        Assert.Equal(5, await second);
    }
}

public class ProviderClientTests
{
    private sealed class Step(int status, string body = "{}", string? etag = null, Action<HttpResponseHeaders>? headers = null)
    {
        public HttpResponseMessage Build()
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (etag is not null) response.Headers.TryAddWithoutValidation("ETag", etag);
            headers?.Invoke(response.Headers);
            return response;
        }
    }

    private sealed class Script(params Step[] steps) : HttpMessageHandler
    {
        private readonly Queue<Step> _steps = new(steps);
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_steps.Dequeue().Build());
        }
    }

    private readonly TestClock _clock = new();
    private static readonly RepoRef Repo = new RepoReferenceParser().Parse("acme/fixture").Repo!;

    private (ProviderClient Client, HostGate Gate) Client(Script script)
    {
        var gate = new HostGate(_clock, TimeSpan.Zero);
        var client = new ProviderClient(new HttpClient(script), Options.Create(new GitHubOptions()), gate,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<ProviderClient>.Instance);
        return (client, gate);
    }

    private const string Meta = """{"full_name":"acme/fixture","stargazers_count":42,"private":false}""";

    [Fact]
    public async Task The_same_repository_asked_about_again_within_minutes_costs_no_request()
    {
        var script = new Script(new Step(200, Meta, "\"v1\""));
        var (client, _) = Client(script);

        var first = await client.GetMetaAsync(Repo, null, default);
        _clock.Advance(TimeSpan.FromMinutes(4));
        var second = await client.GetMetaAsync(Repo, null, default);

        Assert.Equal(42, first!.Stars);
        Assert.Equal(42, second!.Stars);
        var request = Assert.Single(script.Requests);
        Assert.Equal("https://api.github.com/repos/acme/fixture", request.RequestUri!.AbsoluteUri);
        Assert.Equal("2022-11-28", request.Headers.GetValues("X-GitHub-Api-Version").Single());
        Assert.Contains("ark-repo-tracer", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task After_that_the_host_is_only_asked_whether_anything_changed()
    {
        var script = new Script(new Step(200, Meta, "\"v1\""), new Step(304), new Step(200, Meta.Replace("42", "43"), "\"v2\""));
        var (client, _) = Client(script);

        await client.GetMetaAsync(Repo, null, default);
        _clock.Advance(ProviderClient.Fresh + TimeSpan.FromSeconds(1));
        var unchanged = await client.GetMetaAsync(Repo, null, default);
        _clock.Advance(ProviderClient.Fresh + TimeSpan.FromSeconds(1));
        var changed = await client.GetMetaAsync(Repo, null, default);

        Assert.Equal(42, unchanged!.Stars);
        Assert.Equal(43, changed!.Stars);
        Assert.False(script.Requests[0].Headers.Contains("If-None-Match"));
        Assert.Equal("\"v1\"", script.Requests[1].Headers.GetValues("If-None-Match").Single());
        Assert.Equal("\"v1\"", script.Requests[2].Headers.GetValues("If-None-Match").Single());
    }

    [Fact]
    public async Task When_the_allowance_is_spent_no_more_calls_are_made_until_it_is_renewed()
    {
        var reset = _clock.Time.AddMinutes(30);
        var script = new Script(
            new Step(403, """{"message":"API rate limit exceeded"}""", headers: h => { h.Add("x-ratelimit-remaining", "0"); h.Add("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString()); }),
            new Step(200, Meta, "\"v1\""));
        var (client, gate) = Client(script);

        Assert.Null(await client.GetMetaAsync(Repo, null, default));
        Assert.Null(await client.GetMetaAsync(Repo, null, default));
        Assert.Null(await client.GetCiRunsAsync(Repo, null, default));
        Assert.Single(script.Requests);                       // the refusal was not argued with
        Assert.Equal(reset, gate.Resting("api.github.com", own: true));

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(42, (await client.GetMetaAsync(Repo, null, default))!.Stars);
        Assert.Equal(2, script.Requests.Count);
    }

    [Fact]
    public async Task While_the_host_is_being_left_alone_what_is_already_known_is_used()
    {
        var script = new Script(new Step(200, Meta, "\"v1\""), new Step(429, "{}", headers: h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10))));
        var (client, gate) = Client(script);

        await client.GetMetaAsync(Repo, null, default);
        _clock.Advance(ProviderClient.Fresh + TimeSpan.FromSeconds(1));
        var turnedAway = await client.GetMetaAsync(Repo, null, default);     // asked, and told to slow down
        var resting = await client.GetMetaAsync(Repo, null, default);        // not asked at all

        Assert.Equal(42, turnedAway!.Stars);
        Assert.Equal(42, resting!.Stars);
        Assert.Equal(2, script.Requests.Count);
        Assert.NotNull(gate.Resting("api.github.com"));
    }

    [Fact]
    public async Task A_secondary_limit_is_recognised_by_its_message()
    {
        var script = new Script(new Step(403, """{"message":"You have exceeded a secondary rate limit. Please wait a few minutes before you try again."}"""));
        var (client, gate) = Client(script);

        Assert.Null(await client.GetMetaAsync(Repo, null, default));

        Assert.Equal(_clock.Time + HostGate.MinRest, gate.Resting("api.github.com"));
    }

    [Fact]
    public async Task A_refusal_that_is_not_about_rate_is_just_an_answer()
    {
        var script = new Script(new Step(404, """{"message":"Not Found"}"""), new Step(403, """{"message":"Resource not accessible"}"""), new Step(200, Meta, "\"v1\""));
        var (client, gate) = Client(script);

        Assert.Null(await client.GetMetaAsync(Repo, null, default));
        Assert.Null(await client.GetMetaAsync(Repo, null, default));
        Assert.NotNull(await client.GetMetaAsync(Repo, null, default));

        Assert.Null(gate.Resting("api.github.com", own: true));
        Assert.Equal(3, script.Requests.Count);
    }

    [Fact]
    public async Task Nothing_fetched_with_a_visitors_credential_is_kept()
    {
        var token = Fake.GitHubToken(9);
        var script = new Script(new Step(200, Meta.Replace("false", "true"), "\"p1\""), new Step(200, Meta.Replace("false", "true"), "\"p1\""), new Step(200, Meta, "\"v1\""));
        var (client, _) = Client(script);

        var lent = await client.GetMetaAsync(Repo, new RepoCredential(null, token), default);
        await client.GetMetaAsync(Repo, new RepoCredential(null, token), default);
        var anonymous = await client.GetMetaAsync(Repo, null, default);

        Assert.True(lent!.IsPrivate);
        Assert.False(anonymous!.IsPrivate);                  // the private answer was not handed to the next visitor
        Assert.Equal(3, script.Requests.Count);
        Assert.All(script.Requests, r => Assert.False(r.Headers.Contains("If-None-Match")));
        Assert.Equal($"Bearer {token}", script.Requests[0].Headers.Authorization!.ToString());
        Assert.Null(script.Requests[2].Headers.Authorization);
    }

    [Fact]
    public async Task A_renamed_repository_is_followed_once_and_only_on_the_same_host()
    {
        var script = new Script(
            new Step(301, "{}", headers: h => h.Location = new Uri("https://api.github.com/repositories/99")),
            new Step(200, Meta, "\"v1\""),
            new Step(301, "{}", headers: h => h.Location = new Uri("https://elsewhere.example.org/x")));
        var (client, _) = Client(script);

        Assert.Equal(42, (await client.GetMetaAsync(Repo, null, default))!.Stars);
        Assert.Null(await client.GetCiRunsAsync(Repo, null, default));

        Assert.Equal(3, script.Requests.Count);
        Assert.Equal("https://api.github.com/repositories/99", script.Requests[1].RequestUri!.AbsoluteUri);
    }
}
