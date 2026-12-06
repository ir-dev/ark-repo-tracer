using System.Net;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>The steps a trace and a look at plan and usage share, before the road forks.</summary>
public class IntakeTests
{
    /// <summary>A GitHub that approves at the first poll it is asked.</summary>
    private sealed class Approving(string token) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/device/code", StringComparison.Ordinal)
                    ? """{"device_code":"dc","user_code":"AAAA-BBBB","verification_uri":"https://github.com/login/device","interval":0,"expires_in":900}"""
                    : $$"""{"access_token":"{{token}}","token_type":"bearer","scope":"repo"}"""),
            });
    }

    /// <summary>The typed-code flow, and the store its approvals land in. The intake reads the store, whichever flow filled it.</summary>
    private sealed record Github(GitHubDeviceFlow Flow, GitHubGrants Grants)
    {
        public RepoCredential? PeekGrant(string? handle) => Grants.Peek(handle);
    }

    private static Github Flow(string token = "")
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new(new GitHubDeviceFlow(new HttpClient(new Approving(token)), Options.Create(new GitHubOptions { DeviceFlowClientId = "client-id-for-tests" }), cache),
            new GitHubGrants(cache));
    }

    private static RepoIntake Desk(Github? github = null) => new(new RepoReferenceParser(false), (github ?? Flow()).Grants);

    /// <summary>The handle of an approval already given on GitHub.</summary>
    private static async Task<string> ApprovedAsync(Github github)
    {
        var flow = github.Flow;
        var start = (await flow.StartAsync(default))!;
        await Task.Delay(1100);   // "interval": 0 is raised to one second
        Assert.Equal("granted", (await flow.PollAsync(start.Handle, default)).State);
        return start.Handle;
    }

    [Theory]
    [InlineData("usage", Purpose.Usage)]
    [InlineData(" Usage ", Purpose.Usage)]
    [InlineData("trace", Purpose.Trace)]
    [InlineData("", Purpose.Trace)]
    [InlineData(null, Purpose.Trace)]
    [InlineData("delete", Purpose.Trace)]
    public void A_form_names_its_road_and_anything_else_is_a_trace(string? named, Purpose purpose)
    {
        Assert.Equal(purpose, Purposes.Parse(named));
        Assert.Equal(purpose, Purposes.Parse(purpose.Key()));
    }

    [Fact]
    public void One_access_asks_github_for_everything_a_trace_reads_and_nothing_that_writes_more()
    {
        var scopes = GitHubAccess.Scopes.Split(' ');
        Assert.Equal(["repo", "user", "read:org", "read:packages"], scopes);
        Assert.Equal(scopes.Order(), GitHubAccess.ClassicScopes.Order());
        Assert.DoesNotContain(scopes, s => s.StartsWith("write:", StringComparison.Ordinal) || s.StartsWith("delete", StringComparison.Ordinal) || s.StartsWith("admin:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_public_repository_is_cloned_with_nothing_and_its_plan_and_usage_read_with_what_was_lent()
    {
        var lent = new RepoCredential(null, Fake.GitHubToken(3));

        var publicGitHub = AccessPlan.For(isPublic: true, lent, gitHubLook: true);
        Assert.Null(publicGitHub.Git);                // git never sees a token for a public repository
        Assert.Same(lent, publicGitHub.Api);          // the owner's plan, bill and packages are what it was lent for
        Assert.True(publicGitHub.Look);

        var privateGitHub = AccessPlan.For(isPublic: false, lent, gitHubLook: true);
        Assert.Same(lent, privateGitHub.Git);
        Assert.Same(lent, privateGitHub.Api);

        var otherHost = AccessPlan.For(isPublic: false, lent, gitHubLook: false);
        Assert.Same(lent, otherHost.Git);
        Assert.Null(otherHost.Api);                   // a token for another host never reaches GitHub's API
        Assert.False(otherHost.Look);

        var publicElsewhere = AccessPlan.For(isPublic: true, lent, gitHubLook: false);
        Assert.Null(publicElsewhere.Git);
        Assert.Null(publicElsewhere.Api);             // held by nothing: the intake wipes it

        var nothingLent = AccessPlan.For(isPublic: true, null, gitHubLook: true);
        Assert.Null(nothingLent.Api);
        Assert.True(nothingLent.Look);                // without access, everything anyone may read is still read
    }

    [Fact]
    public void Only_a_public_github_repository_with_nothing_lent_asks_which_report_before_it_is_traced()
    {
        var lent = new RepoCredential(null, Fake.GitHubToken(3));

        Assert.True(AccessPlan.AsksFirst(isPublic: true, lent: null, gitHubLook: true, withoutAccess: false));

        Assert.False(AccessPlan.AsksFirst(isPublic: true, lent: null, gitHubLook: true, withoutAccess: true));   // chosen: not asked again
        Assert.False(AccessPlan.AsksFirst(isPublic: true, lent, gitHubLook: true, withoutAccess: false));        // access came with the request
        Assert.False(AccessPlan.AsksFirst(isPublic: false, lent: null, gitHubLook: true, withoutAccess: false)); // private: access is the only way in
        Assert.False(AccessPlan.AsksFirst(isPublic: true, lent: null, gitHubLook: false, withoutAccess: false)); // public elsewhere: a token adds nothing
    }

    [Theory]
    [InlineData("none")]
    [InlineData(" None ")]
    public void The_report_without_access_takes_nothing_lent_whatever_the_request_carries(string chose)
    {
        var embedded = Fake.GitHubToken(4);
        var request = new StartRequest
        {
            Input = $"https://x-access-token:{embedded}@github.com/owner/repo.git", Token = Fake.GitHubToken(3), Username = "someone", Access = chose,
        };

        var intake = Desk().Open(request, out var error)!;

        Assert.Null(error);
        Assert.True(intake.WithoutAccess);
        Assert.Null(intake.Credential);
        Assert.Equal("none", intake.Mode);
        Assert.Equal("owner/repo", intake.Repo.Path);
        Assert.True(intake.Spend());   // nothing to spend
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("token")]
    [InlineData("nonesuch")]
    public void Anything_but_none_leaves_the_choice_open(string? chose)
    {
        var typed = Fake.GitHubToken(5);

        var plain = Desk().Open(new StartRequest { Input = "owner/repo", Access = chose }, out _)!;
        var lending = Desk().Open(new StartRequest { Input = "owner/repo", Access = chose, Token = typed }, out _)!;

        Assert.False(plain.WithoutAccess);
        Assert.Null(plain.Credential);
        Assert.False(lending.WithoutAccess);
        Assert.Equal(typed, lending.Credential!.Secret);
    }

    [Fact]
    public async Task Choosing_the_report_without_access_leaves_an_approval_unspent()
    {
        var flow = Flow(Fake.GitHubToken(11));
        var handle = await ApprovedAsync(flow);

        var intake = Desk(flow).Open(new StartRequest { Input = "owner/repo", Grant = handle, Access = StartRequest.NoAccess }, out _)!;
        intake.Spend();

        Assert.Null(intake.Credential);
        Assert.True(intake.WithoutAccess);
        Assert.NotNull(flow.PeekGrant(handle));   // still the visitor's, for the enhanced report or nothing
    }

    [Theory]
    [InlineData("acme", true, "an owner or billing manager of @acme")]
    [InlineData("octocat", false, "@octocat themselves")]
    [InlineData("someone", null, "@someone themselves (for an organization, an owner or billing manager)")]
    [InlineData(null, null, "the owner themselves (for an organization, an owner or billing manager)")]
    public void The_choice_names_whose_access_can_show_a_plan_and_a_bill(string? owner, bool? isOrg, string who) =>
        Assert.Equal(who, Controllers.IntakeController.WhoCanShow(owner, isOrg));

    [Fact]
    public void Text_that_is_not_a_repository_opens_nothing()
    {
        var intake = Desk().Open(new StartRequest { Input = "   ", Purpose = "usage" }, out var error);

        Assert.Null(intake);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("trace", Purpose.Trace)]
    [InlineData("usage", Purpose.Usage)]
    public void Both_roads_read_the_same_repository_from_the_same_text(string named, Purpose purpose)
    {
        var intake = Desk().Open(new StartRequest { Input = "git clone https://github.com/ir-dev/ark-repo-tracer.git", Purpose = named }, out var error)!;

        Assert.Null(error);
        Assert.Equal(purpose, intake.Purpose);
        Assert.Equal("ir-dev/ark-repo-tracer", intake.Repo.Path);
        Assert.Null(intake.Credential);
        Assert.Equal("none", intake.Mode);
        intake.Spend();   // nothing to spend, and nothing breaks
    }

    [Fact]
    public void A_typed_token_is_used_before_one_embedded_in_the_link()
    {
        var typed = Fake.GitHubToken(3);
        var embedded = Fake.GitHubToken(4);
        var link = $"https://x-access-token:{embedded}@github.com/owner/repo.git";

        var withBoth = Desk().Open(new StartRequest { Input = link, Token = $" {typed} ", Username = "someone" }, out _)!;
        var linkOnly = Desk().Open(new StartRequest { Input = link }, out _)!;

        Assert.Equal("token", withBoth.Mode);
        Assert.Equal(typed, withBoth.Credential!.Secret);
        Assert.Equal("someone", withBoth.Credential.Username);
        Assert.Equal("embedded", linkOnly.Mode);
        Assert.Equal(embedded, linkOnly.Credential!.Secret);
    }

    [Fact]
    public void A_token_longer_than_any_host_issues_is_not_taken()
    {
        var intake = Desk().Open(new StartRequest { Input = "owner/repo", Token = new string('a', RepoIntake.MaxToken + 1) }, out _)!;

        Assert.Null(intake.Credential);
        Assert.Equal("none", intake.Mode);
    }

    [Fact]
    public async Task An_approval_is_only_looked_at_until_a_destination_spends_it()
    {
        var token = Fake.GitHubToken(6);
        var flow = Flow(token);
        var handle = await ApprovedAsync(flow);
        var desk = Desk(flow);

        var intake = desk.Open(new StartRequest { Input = "owner/repo", Grant = handle, Purpose = "usage" }, out _)!;

        Assert.Equal("device", intake.Mode);
        Assert.Equal(token, intake.Credential!.Secret);
        Assert.NotNull(flow.PeekGrant(handle));   // opening an intake spends nothing

        intake.Spend();

        Assert.Null(flow.PeekGrant(handle));
        Assert.Equal("none", desk.Open(new StartRequest { Input = "owner/repo", Grant = handle }, out _)!.Mode);
    }

    [Fact]
    public async Task An_approval_given_on_github_is_never_offered_to_another_host()
    {
        var flow = Flow(Fake.GitHubToken(8));
        var handle = await ApprovedAsync(flow);

        var intake = Desk(flow).Open(new StartRequest { Input = "https://gitlab.com/group/project", Grant = handle }, out _)!;

        Assert.Null(intake.Credential);
        Assert.Equal("none", intake.Mode);
        Assert.NotNull(flow.PeekGrant(handle));
    }

    [Fact]
    public async Task A_typed_token_leaves_an_approval_unspent()
    {
        var typed = Fake.GitHubToken(9);
        var flow = Flow(Fake.GitHubToken(10));
        var handle = await ApprovedAsync(flow);

        var intake = Desk(flow).Open(new StartRequest { Input = "owner/repo", Token = typed, Grant = handle }, out _)!;
        intake.Spend();

        Assert.Equal("token", intake.Mode);
        Assert.Equal(typed, intake.Credential!.Secret);
        Assert.NotNull(flow.PeekGrant(handle));
    }

    [Theory]
    [InlineData("https://x-access-token:SECRET@github.com/owner/repo.git", "owner/repo")]
    [InlineData("git clone -b release https://github.com/owner/repo", "owner/repo@release")]
    [InlineData("#1296269", "1296269")]
    public void A_repository_is_kept_as_a_reference_that_reads_back_the_same_and_carries_no_credential(string pasted, string kept)
    {
        var desk = Desk();
        var repo = desk.Read(pasted).Repo!;

        var reference = RepoIntake.Reference(repo);
        var again = desk.Read(reference).Repo!;

        Assert.Equal(kept, reference);
        Assert.Equal(repo.Path, again.Path);
        Assert.Equal(repo.Branch, again.Branch);
        Assert.Equal(repo.NumericId, again.NumericId);
        Assert.Null(desk.Read(reference).EmbeddedCredential);
    }
}
