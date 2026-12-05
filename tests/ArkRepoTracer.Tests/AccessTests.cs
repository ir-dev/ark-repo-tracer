using System.Net;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

public class AccessGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.8.9.10")]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("::ffff:127.0.0.1")]
    public void Internal_addresses_are_refused(string address)
    {
        Assert.True(AccessProbeService.IsInternal(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("140.82.112.3")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2606:50c0:8000::154")]
    public void Public_addresses_are_allowed(string address)
    {
        Assert.False(AccessProbeService.IsInternal(IPAddress.Parse(address)));
    }

    [Fact]
    public void Ls_remote_output_gives_the_default_branch_and_counts()
    {
        var sha = new string('c', 40);
        var output = $"ref: refs/heads/main\tHEAD\n{sha}\tHEAD\n{sha}\trefs/heads/main\n{sha}\trefs/heads/stable\n{sha}\trefs/tags/1.0\n{sha}\trefs/tags/1.0^{{}}\n{sha}\trefs/pull/7/head\n";

        var (branch, head, branches, tags) = AccessProbeService.ParseLsRemote(output);

        Assert.Equal("main", branch);
        Assert.Equal(sha, head);
        Assert.Equal(2, branches);
        Assert.Equal(1, tags);
    }

    [Theory]
    // What git prints when GitHub answers 401 to the token and git may not ask for another.
    [InlineData("fatal: could not read username for 'https://github.com': terminal prompts disabled", "did not recognise")]
    [InlineData("remote: invalid username or token.\nfatal: authentication failed for 'https://github.com/o/r.git/'", "did not recognise")]
    // A token GitHub knows, but which was not given this repository's contents.
    [InlineData("remote: write access to repository not granted.\nfatal: unable to access 'https://github.com/o/r.git/': the requested url returned error: 403", "Contents to Read-only")]
    public void A_rejected_token_is_told_apart_from_one_without_permission(string gitError, string expected)
    {
        var repo = new RepoRef
        {
            Provider = RepoProvider.GitHub, Host = "github.com", Path = "o/r",
            CloneUrl = "https://github.com/o/r.git", WebUrl = "https://github.com/o/r",
        };

        Assert.Contains(expected, AccessProbeService.RejectionMessage(repo, gitError));
    }

    [Fact]
    public void Git_output_is_redacted_before_anyone_sees_it()
    {
        var token = Fake.GitHubToken(3);
        var credential = new RepoCredential("someone", token);

        var text = AccessProbeService.Redact($"fatal: unable to access 'https://someone:{token}@example.org/x.git/'", credential);

        Assert.DoesNotContain(token, text);
        Assert.Contains("***", text);
    }

    [Fact]
    public void A_wiped_credential_gives_nothing_back()
    {
        var credential = new RepoCredential(null, Fake.GitHubToken(4));

        credential.Wipe();

        Assert.True(credential.IsWiped);
        Assert.Throws<InvalidOperationException>(() => credential.Secret);
        Assert.Equal("RepoCredential(***)", credential.ToString());
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", false)]
    [InlineData("0123456789abcdef0123456789abcde", false)]
    [InlineData("../../../etc/passwd", false)]
    [InlineData("0123456789abcdef0123456789abcdef/..", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_well_formed_report_id_reaches_the_disk(string? id, bool valid)
    {
        Assert.Equal(valid, ReportStore.IsValidId(id));
    }
}

public class GitHubDeviceFlowTests
{
    private sealed class Script(params string[] bodies) : HttpMessageHandler
    {
        private readonly Queue<string> _bodies = new(bodies);
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.RequestUri} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct))}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_bodies.Dequeue(), System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private static GitHubDeviceFlow Flow(Script script, string clientId = "client-id-for-tests") =>
        new(new HttpClient(script), Options.Create(new GitHubOptions { DeviceFlowClientId = clientId }), new MemoryCache(new MemoryCacheOptions()));

    [Fact]
    public async Task Without_a_client_id_the_flow_is_off()
    {
        var script = new Script();
        var flow = Flow(script, "");

        Assert.False(flow.Enabled);
        Assert.Null(await flow.StartAsync(default));
        Assert.Empty(script.Requests);
    }

    [Fact]
    public async Task The_visitor_gets_a_code_and_a_handle_but_never_the_device_code()
    {
        var deviceCode = Fake.Chars(40, 21);
        var flow = Flow(new Script($$"""{"device_code":"{{deviceCode}}","user_code":"WDJB-MJHT","verification_uri":"https://github.com/login/device","interval":0,"expires_in":900}"""));

        var start = await flow.StartAsync(default);

        Assert.NotNull(start);
        Assert.Equal("WDJB-MJHT", start!.UserCode);
        Assert.Matches("^[a-f0-9]{32}$", start.Handle);
        Assert.DoesNotContain(deviceCode, start.ToString());
    }

    [Fact]
    public async Task A_grant_is_handed_to_exactly_one_trace()
    {
        var token = Fake.GitHubToken(5);
        var script = new Script(
            """{"device_code":"dc","user_code":"AAAA-BBBB","verification_uri":"https://github.com/login/device","interval":0,"expires_in":900}""",
            """{"error":"authorization_pending"}""",
            $$"""{"access_token":"{{token}}","token_type":"bearer","scope":"repo"}""");
        var flow = Flow(script);
        var start = (await flow.StartAsync(default))!;

        // "interval": 0 is raised to one second, so the first poll is too early and does not call GitHub.
        Assert.Equal("pending", (await flow.PollAsync(start.Handle, default)).State);
        Assert.Single(script.Requests);

        await Task.Delay(1100);
        Assert.Equal("pending", (await flow.PollAsync(start.Handle, default)).State);
        await Task.Delay(1100);
        var granted = await flow.PollAsync(start.Handle, default);

        Assert.Equal("granted", granted.State);
        Assert.DoesNotContain(token, granted.ToString());
        Assert.Equal(token, flow.PeekGrant(start.Handle)!.Secret);
        Assert.Equal(token, flow.TakeGrant(start.Handle)!.Secret);
        Assert.Null(flow.TakeGrant(start.Handle));
        Assert.Null(flow.PeekGrant(start.Handle));
    }

    [Fact]
    public async Task A_refusal_on_github_ends_the_flow()
    {
        var script = new Script(
            """{"device_code":"dc","user_code":"AAAA-BBBB","verification_uri":"https://github.com/login/device","interval":0,"expires_in":900}""",
            """{"error":"access_denied"}""");
        var flow = Flow(script);
        var start = (await flow.StartAsync(default))!;

        await Task.Delay(1100);

        Assert.Equal("denied", (await flow.PollAsync(start.Handle, default)).State);
        Assert.Equal("expired", (await flow.PollAsync(start.Handle, default)).State);
        Assert.Null(flow.TakeGrant(start.Handle));
    }

    [Fact]
    public async Task An_unknown_handle_gets_nothing()
    {
        var flow = Flow(new Script());

        Assert.Equal("expired", (await flow.PollAsync(new string('0', 32), default)).State);
        Assert.Null(flow.TakeGrant(new string('0', 32)));
        Assert.Null(flow.TakeGrant(null));
    }
}
