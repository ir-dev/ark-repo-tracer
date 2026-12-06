using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>"Authorize with GitHub" by redirect: the start, the return, and what a return may not do.</summary>
public class GitHubWebFlowTests
{
    private const string Callback = "https://tracer.example/auth/github/callback";

    private sealed class Script(params string[] bodies) : HttpMessageHandler
    {
        private readonly Queue<string> _bodies = new(bodies);
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.RequestUri} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct))}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_bodies.Dequeue(), Encoding.UTF8, "application/json") };
        }
    }

    private sealed record Rig(GitHubWebFlow Flow, GitHubGrants Grants, Script GitHub, string Secret);

    private static Rig Make(params string[] answers)
    {
        var secret = Fake.Chars(40, 31);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var script = new Script(answers);
        var options = Options.Create(new GitHubOptions { ClientId = "client-id-for-tests", ClientSecret = secret });
        return new Rig(new GitHubWebFlow(new HttpClient(script), options, cache), new GitHubGrants(cache), script, secret);
    }

    private static string Token(string token) => $$"""{"access_token":"{{token}}","token_type":"bearer","scope":"repo"}""";

    private static System.Collections.Specialized.NameValueCollection Query(string url) => HttpUtility.ParseQueryString(new Uri(url).Query);

    [Theory]
    [InlineData("", "", "", ApprovalKind.None)]
    [InlineData("", "", "device-id", ApprovalKind.Device)]
    [InlineData("id", "", "", ApprovalKind.None)]                 // an id alone approves nothing
    [InlineData("id", "secret", "", ApprovalKind.Redirect)]
    [InlineData("", "secret", "device-id", ApprovalKind.Redirect)]   // the device flow's id stands in
    [InlineData("id", "secret", "device-id", ApprovalKind.Redirect)]
    [InlineData("", "secret", "", ApprovalKind.None)]
    public void The_redirect_is_offered_where_a_secret_is_configured_and_the_typed_code_otherwise(string id, string secret, string deviceId, ApprovalKind kind)
    {
        var options = new GitHubOptions { ClientId = id, ClientSecret = secret, DeviceFlowClientId = deviceId };

        Assert.Equal(kind, options.Approval);
    }

    [Fact]
    public void Without_a_secret_the_flow_is_off()
    {
        var flow = new GitHubWebFlow(new HttpClient(new Script()), Options.Create(new GitHubOptions { ClientId = "id" }), new MemoryCache(new MemoryCacheOptions()));

        Assert.False(flow.Enabled);
        Assert.Null(flow.Begin(Purpose.Trace, "owner/repo", Callback));
    }

    [Theory]
    [InlineData(Purpose.Trace, GitHubDeviceFlow.TraceScope)]
    [InlineData(Purpose.Usage, GitHubDeviceFlow.UsageScope)]
    public void The_visitor_is_sent_to_github_with_the_scopes_of_one_road_and_nothing_of_the_secret(Purpose purpose, string scope)
    {
        var rig = Make();

        var start = rig.Flow.Begin(purpose, "owner/repo", Callback)!;
        var query = Query(start.Url);

        Assert.StartsWith("https://github.com/login/oauth/authorize?", start.Url);
        Assert.Equal("client-id-for-tests", query["client_id"]);
        Assert.Equal(Callback, query["redirect_uri"]);
        Assert.Equal(scope, query["scope"]);
        Assert.Matches("^[a-f0-9]{32}$", query["state"]!);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", query["code_challenge"]!);
        Assert.Matches("^[a-f0-9]{32}$", start.Nonce);
        Assert.NotEqual(start.Nonce, query["state"]);
        Assert.DoesNotContain(rig.Secret, start.Url);
        Assert.DoesNotContain("owner", start.Url);   // what was asked about never travels through GitHub
        Assert.Empty(rig.GitHub.Requests);
    }

    [Fact]
    public async Task A_return_from_github_becomes_a_grant_and_the_place_to_carry_on()
    {
        var token = Fake.GitHubToken(41);
        var rig = Make(Token(token));
        var start = rig.Flow.Begin(Purpose.Usage, "owner/repo", Callback)!;
        var sent = Query(start.Url);

        var back = await rig.Flow.CompleteAsync(sent["state"], "code-from-github", null, start.Nonce, default);

        Assert.Equal("approved", back.Outcome);
        Assert.Equal(Purpose.Usage, back.Purpose);
        Assert.Matches("^[a-f0-9]{32}$", back.Handle!);
        Assert.DoesNotContain(token, back.ToString());
        Assert.Equal(token, rig.Grants.Peek(back.Handle)!.Secret);

        // The exchange proves both ends: the app by its secret, the browser by the verifier behind the challenge.
        var exchange = HttpUtility.ParseQueryString(Assert.Single(rig.GitHub.Requests).Split(' ', 2)[1]);
        Assert.StartsWith("https://github.com/login/oauth/access_token ", rig.GitHub.Requests[0]);
        Assert.Equal(rig.Secret, exchange["client_secret"]);
        Assert.Equal("code-from-github", exchange["code"]);
        Assert.Equal(Callback, exchange["redirect_uri"]);
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(exchange["code_verifier"]!))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(sent["code_challenge"], challenge);

        // The page is told once where the visitor was headed, and only while the approval is unused.
        Assert.Equal(new ResumePoint(Purpose.Usage, "owner/repo"), rig.Grants.TakeResume(back.Handle));
        Assert.Null(rig.Grants.TakeResume(back.Handle));
        Assert.Equal(token, rig.Grants.Take(back.Handle)!.Secret);
        Assert.Null(rig.Grants.Peek(back.Handle));
    }

    [Fact]
    public async Task A_state_is_good_for_one_return()
    {
        var rig = Make(Token(Fake.GitHubToken(42)));
        var start = rig.Flow.Begin(Purpose.Trace, "owner/repo", Callback)!;
        var state = Query(start.Url)["state"];

        Assert.Equal("approved", (await rig.Flow.CompleteAsync(state, "code", null, start.Nonce, default)).Outcome);
        Assert.Equal("expired", (await rig.Flow.CompleteAsync(state, "code", null, start.Nonce, default)).Outcome);
        Assert.Single(rig.GitHub.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000000000000000000000000000000")]
    public async Task Only_the_browser_that_left_for_github_can_finish(string? nonce)
    {
        var rig = Make();
        var start = rig.Flow.Begin(Purpose.Trace, "owner/repo", Callback)!;
        var state = Query(start.Url)["state"];

        var back = await rig.Flow.CompleteAsync(state, "code", null, nonce, default);

        Assert.Equal("expired", back.Outcome);
        Assert.Null(back.Handle);
        Assert.Empty(rig.GitHub.Requests);   // the code is never exchanged for a stranger
        // And the start is spent: the right browser arriving later finds nothing either.
        Assert.Equal("expired", (await rig.Flow.CompleteAsync(state, "code", null, start.Nonce, default)).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-state")]
    [InlineData("ffffffffffffffffffffffffffffffff")]
    public async Task A_return_nobody_started_is_refused_without_asking_github(string? state)
    {
        var rig = Make();
        rig.Flow.Begin(Purpose.Trace, "owner/repo", Callback);

        Assert.Equal("expired", (await rig.Flow.CompleteAsync(state, "code", null, new string('0', 32), default)).Outcome);
        Assert.Empty(rig.GitHub.Requests);
    }

    [Theory]
    [InlineData("access_denied", "denied")]
    [InlineData("redirect_uri_mismatch", "failed")]
    public async Task A_refusal_on_github_lends_nothing_and_says_where_the_visitor_was(string error, string outcome)
    {
        var rig = Make();
        var start = rig.Flow.Begin(Purpose.Usage, "owner/repo", Callback)!;

        var back = await rig.Flow.CompleteAsync(Query(start.Url)["state"], null, error, start.Nonce, default);

        Assert.Equal(outcome, back.Outcome);
        Assert.Equal(Purpose.Usage, back.Purpose);
        Assert.Equal("owner/repo", back.Input);
        Assert.Null(back.Handle);
        Assert.Empty(rig.GitHub.Requests);
    }

    [Fact]
    public async Task A_code_github_will_not_exchange_lends_nothing()
    {
        var rig = Make("""{"error":"bad_verification_code","error_description":"The code passed is incorrect or expired."}""");
        var start = rig.Flow.Begin(Purpose.Trace, "owner/repo", Callback)!;

        var back = await rig.Flow.CompleteAsync(Query(start.Url)["state"], "stale-code", null, start.Nonce, default);

        Assert.Equal("failed", back.Outcome);
        Assert.Null(back.Handle);
    }

    [Fact]
    public void An_approval_from_the_typed_code_has_nowhere_to_resume()
    {
        var grants = new GitHubGrants(new MemoryCache(new MemoryCacheOptions()));
        var handle = GitHubGrants.NewHandle();
        grants.Put(handle, new RepoCredential(null, Fake.GitHubToken(43)));

        Assert.Null(grants.TakeResume(handle));
        Assert.Null(grants.TakeResume(null));
        Assert.NotNull(grants.Peek(handle));
    }
}
