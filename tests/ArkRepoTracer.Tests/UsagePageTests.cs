using System.Net;
using ArkRepoTracer.Controllers;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

/// <summary>
/// The pages themselves, rendered by the app's own views on a loopback port: the look's page with its packages, storage
/// and findings, and the lexicon's page. Nothing leaves the machine.
/// </summary>
public sealed class UsagePageTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _http;
    private readonly UsageLooks _looks = new(new MemoryCache(new MemoryCacheOptions()));
    private readonly string _data = Path.Combine(Path.GetTempPath(), "ark-rt-pages-" + Guid.NewGuid().ToString("N"));

    private static string ContentRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ArkRepoTracer");
            if (File.Exists(Path.Combine(candidate, "ArkRepoTracer.csproj"))) return candidate;
        }
        throw new DirectoryNotFoundException("src/ArkRepoTracer");
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(UsageController).Assembly.GetName().Name,
            ContentRootPath = ContentRoot(),
            EnvironmentName = "Development",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllersWithViews();
        builder.Services.AddMemoryCache();
        builder.Services.Configure<GitHubOptions>(_ => { });
        builder.Services.AddSingleton(_looks);
        builder.Services.AddSingleton(new UsageLexicon(NullLogger<UsageLexicon>.Instance));
        builder.Services.AddSingleton(new ReportStore(_data, new TracerOptions(), 30, NullLogger<ReportStore>.Instance));
        builder.Services.AddSingleton<GitHubGrants>();
        _app = builder.Build();
        _app.MapControllers();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
    }

    private async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Get(string path, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null) request.Headers.Add("Cookie", $"{LookCookie.Name}={key}");
        var response = await _http!.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    [Fact]
    public async Task The_look_page_shows_storage_packages_and_findings_with_commands_to_copy()
    {
        var ownerKey = GitHubGrants.NewHandle();
        var (look, _) = await UsageFindingsTests.OwnerLike(ownerKey);
        _looks.Put(look);

        var (status, html, response) = await Get($"/usage/{look.Id}", ownerKey);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("id=\"findings\"", html);
        Assert.Contains("id=\"finding-actions.storage.artifacts\"", html);
        Assert.Contains("id=\"packages\"", html);
        Assert.Contains("The packages were not read", html);
        Assert.Contains("data-copy=\"f1-r3-cmd-1\"", html);
        Assert.Contains("<pre class=\"prompt\" id=\"f1-r3-cmd-1\">", html);
        Assert.Contains("/repos/acme/app/actions/artifacts", html);                      // filled in for this repository
        Assert.Contains("<mark class=\"fill\"", html);
        Assert.Contains($"/usage/{look.Id}/record.json", html);
        Assert.Contains("Download this as a record", html);
        Assert.Contains("href=\"/method/usage#problem-actions.storage.artifacts\"", html);
        Assert.Contains("What more access would show", html);
        Assert.DoesNotContain("id=\"storage\"", html);                                   // no bill, no storage by repository
        Assert.DoesNotContain("_pat_", html);

        // The record link carries a picked plan, as the page does.
        var (_, picked, _) = await Get($"/usage/{look.Id}?plan=free", ownerKey);
        Assert.Contains($"/usage/{look.Id}/record.json?plan=free", picked);

        // Another browser sees the page is gone.
        var (otherStatus, otherHtml, _) = await Get($"/usage/{look.Id}", GitHubGrants.NewHandle());
        Assert.Equal(HttpStatusCode.NotFound, otherStatus);
        Assert.DoesNotContain("findings", otherHtml);
    }

    [Fact]
    public async Task With_the_bill_and_the_packages_the_page_ranks_them_and_says_no_size_is_given()
    {
        const string Bill = """
            {"usageItems":[
              {"date":"2026-12-02T00:00:00Z","product":"actions","sku":"actions_storage","quantity":216,"unitType":"GigabyteHours","grossAmount":0.07,"discountAmount":0.07,"netAmount":0,"repositoryName":"acme/app"},
              {"date":"2026-12-02T00:00:00Z","product":"packages","sku":"packages_storage","quantity":108,"unitType":"GigabyteHours","grossAmount":0.03,"discountAmount":0.03,"netAmount":0,"repositoryName":"acme/site"}
            ]}
            """;
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On(UsageRig.BillPath, Bill);
            UsageRig.NoPackages(g);
            g.On(UsageRig.PackagesList("/users/acme", "npm"), """[{"name":"web-ui","visibility":"private","version_count":140,"repository":{"full_name":"acme/site","private":false}}]""")
             .On(UsageRig.PackagesList("/users/acme", "container"), """[{"name":"app/api","visibility":"private","version_count":3,"repository":{"full_name":"acme/app","private":true}}]""")
             .On("/users/acme/packages/npm/web-ui/versions?per_page=100&state=active", """[{"id":1,"name":"1.0.0","created_at":"2026-01-01T00:00:00Z"}]""")
             .On("/users/acme/packages/container/app%2Fapi/versions?per_page=100&state=active", """[{"id":2,"name":"sha256:aa","created_at":"2026-12-01T00:00:00Z","metadata":{"container":{"tags":[]}}}]""");
        }, "repo, user, read:packages");
        var ownerKey = GitHubGrants.NewHandle();
        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(81)), ownerKey);
        _looks.Put(look);

        var (status, html, _) = await Get($"/usage/{look.Id}", ownerKey);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("id=\"storage\"", html);
        Assert.Contains("Storage by repository", html);
        Assert.Contains("this one", html);
        Assert.Contains("web-ui", html);
        Assert.Contains("≈ 1 GB (estimate)", WebUtility.HtmlDecode(html));                                        // 108 GB-hours over 108 hours, all web-ui's
        Assert.Contains(">free<", html);                                                     // a container image on ghcr.io
        Assert.Contains("id=\"finding-packages.storage.excessive\"", html);
        Assert.Contains("/users/acme/packages/npm/web-ui/versions", html);                  // a command filled in for the package
    }

    [Fact]
    public async Task Plan_health_says_what_to_do_first_and_lists_each_check_on_a_row_of_its_own()
    {
        var ownerKey = GitHubGrants.NewHandle();
        var look = await PlanAdviceTests.Look(PlanAdviceTests.ArtifactsMonthOver, ownerKey: ownerKey);
        _looks.Put(look);

        var (status, html, _) = await Get($"/usage/{look.Id}", ownerKey);
        var text = WebUtility.HtmlDecode(html);
        var card = html[html.IndexOf("id=\"plan-health\"", StringComparison.Ordinal)..];
        card = card[..card.IndexOf("id=\"intake\"", StringComparison.Ordinal)];

        Assert.Equal(HttpStatusCode.OK, status);
        // What to do, in plain words, before the checks.
        Assert.Contains("id=\"plan-advice-1\"", card);
        Assert.True(card.IndexOf("id=\"plan-advice-1\"", StringComparison.Ordinal) < card.IndexOf("class=\"factors plan-factors\"", StringComparison.Ordinal));
        Assert.Contains("Free the storage your Actions artifacts take", card);
        Assert.Contains("All 5 GB of the Actions and Packages storage is Actions artifacts", card);
        Assert.Contains("Delete the artifacts you no longer need", card);
        Assert.Contains("Cannot be undone", card);
        // Each step links to its resolution further down the page, where its commands are filled in.
        Assert.Contains("href=\"#f1-r3\"", card);
        Assert.Contains("id=\"f1-r3\"", html);
        Assert.Contains("href=\"/method/usage#recommendation-recommend.shared-storage-artifacts\"", card);
        // The checks: one row each, icon, label with its band in words, value; no label drawn over its value.
        Assert.DoesNotContain("plain-list factors", card);
        Assert.Contains("<span class=\"ic t-bad\" aria-hidden=\"true\">!</span>", card);
        Assert.Contains("under 80% of the included amount", card);
        Assert.DoesNotContain("otherwise", card);
        Assert.Contains("From the packages: evidence that never moves the status", text);
    }

    [Fact]
    public async Task The_versions_line_counts_private_packages_only_and_says_so_or_says_nothing()
    {
        // An open-source account: only public ghcr images, full of untagged and old versions.
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            UsageRig.NoPackages(g);
            g.On(UsageRig.PackagesList("/users/acme", "container"), """[{"name":"site","visibility":"public","version_count":2}]""")
             .On("/users/acme/packages/container/site/versions?per_page=100&state=active",
                 """[{"id":1,"name":"sha256:aa","created_at":"2026-01-01T00:00:00Z","metadata":{"container":{"tags":[]}}},{"id":2,"name":"sha256:bb","created_at":"2026-02-01T00:00:00Z","metadata":{"container":{"tags":[]}}}]""");
        }, "repo, user, read:packages");
        var ownerKey = GitHubGrants.NewHandle();
        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(82)), ownerKey);
        _looks.Put(look);

        var (status, html, _) = await Get($"/usage/{look.Id}", ownerKey);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("id=\"packages\"", html);
        Assert.DoesNotContain("0 untagged container versions", html);                       // the private ones: none
        Assert.DoesNotContain("Among the versions read", html);
        Assert.DoesNotContain(", .", html);
    }

    [Fact]
    public async Task Questions_not_asked_for_want_of_a_scope_are_not_told_as_refused_by_github()
    {
        // A classic token with repo and user, without read:packages: the packages are never asked for.
        var rig = new UsageRig(g => { UsageRig.Account(g); UsageRig.NoPackages(g); }, "repo, user");
        var ownerKey = GitHubGrants.NewHandle();
        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(83)), ownerKey);
        _looks.Put(look);

        var (_, html, _) = await Get($"/usage/{look.Id}", ownerKey);
        var text = WebUtility.HtmlDecode(html);

        Assert.DoesNotContain("GitHub refused", text);
        Assert.Contains("1 question was not asked, because the access you lent lacks read:packages", text);
        Assert.Contains("up to about thirty read requests", text);                          // what one look may ask, as it is
        Assert.DoesNotContain("about a dozen", text);
    }

    [Fact]
    public async Task The_lexicon_has_a_page_and_the_score_method_links_to_it()
    {
        var (status, html, _) = await Get("/method/usage");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("How usage findings are drawn", html);
        Assert.Contains("id=\"problem-packages.storage.excessive\"", html);
        Assert.Contains("id=\"res-artifacts.delete-existing\"", html);
        Assert.Contains("id=\"recommendations\"", html);
        Assert.Contains("id=\"recommendation-recommend.shared-storage-artifacts\"", html);
        Assert.Contains("href=\"#recommendation-recommend.shared-storage-packages\"", html);      // from the problem's card
        Assert.Contains("only when this month already counts more than the plan includes", html);
        Assert.Contains("href=\"/method/usage-lexicon.json\"", html);
        Assert.Contains("<mark class=\"fill\"", html);
        Assert.Contains("Destructive", html);
        // A resolution the lexicon calls reversible, with a step that deletes for good, does not show a green "Reversible".
        var move = html[html.IndexOf("id=\"res-packages.move-to-cloud-registry\"", StringComparison.Ordinal)..];
        move = move[..move.IndexOf("</summary>", StringComparison.Ordinal)];
        Assert.Contains("Some steps cannot be undone", move);
        Assert.DoesNotContain(">Reversible<", move);

        var (jsonStatus, json, response) = await Get("/method/usage-lexicon.json");
        Assert.Equal(HttpStatusCode.OK, jsonStatus);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(System.Text.Encoding.UTF8.GetString(UsageLexicon.ReadEmbedded()!), json);

        var (_, score, _) = await Get("/method/score");
        Assert.Contains("href=\"/method/usage\"", score);
    }

    [Fact]
    public async Task With_the_bill_the_page_names_where_to_start_how_long_it_is_kept_and_fills_the_advice_in()
    {
        var ownerKey = GitHubGrants.NewHandle();
        var (look, _) = await AccountTargetsTests.AccountWide(ownerKey);
        _looks.Put(look);

        var (status, html, _) = await Get($"/usage/{look.Id}", ownerKey);
        var text = WebUtility.HtmlDecode(html);

        Assert.Equal(HttpStatusCode.OK, status);
        // Where to start: the account's other repository, its artifacts by what deleting them spares, the packages by repository.
        Assert.Contains("id=\"targets\"", html);
        Assert.Contains("Artifacts, by what deleting them now spares", text);
        Assert.Contains("<code>nightly-#</code>", html);
        Assert.Contains(">left behind</span>", html);
        Assert.Contains("Package storage, by repository", text);
        Assert.Contains("<b>lib-core</b>", html);
        // How long it is kept: each repository's setting, the expiry schedule, packages until deleted, the bill's history.
        Assert.Contains("id=\"retention\"", html);
        Assert.Contains("How long it is kept", text);
        Assert.Contains("at most 400 days", text);
        Assert.Contains("Left alone, 100 MB of the", text);
        Assert.Contains("GitHub never expires a package version", text);
        Assert.Contains("only the past 24 months", text);
        // Storage by repository: what each held on the latest whole day, and the change since the 1st.
        Assert.Contains("Held 4 Dec", text);
        Assert.Contains("Since 1 Dec", text);
        Assert.Contains("+5 GB", text);
        // The advice, made for the account: its values marked, and how many came from the look.
        Assert.Contains("starting in <span class=\"yours\" title=\"From this look\">acme/api</span>", html);
        Assert.Contains("values these words use came from this look; they are marked.", text);
        Assert.DoesNotContain("{top_artifact_repo}", html);
        Assert.DoesNotContain("evil/other/actions", html);
    }

    [Fact]
    public async Task The_lexicon_page_lists_every_variable_and_shows_them_in_the_recommendations_as_written()
    {
        var (status, html, _) = await Get("/method/usage");
        var text = WebUtility.HtmlDecode(html);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("id=\"variables\"", html);
        Assert.Contains("What a recommendation fills in", text);
        foreach (var id in UsageVariables.Known) Assert.Contains($"id=\"variable-{id}\"", html);
        Assert.Contains("<span class=\"var\"", html);
        Assert.Contains(">{top_artifact_repo}</span>", html);
        Assert.Contains("unless the repository with the most artifact storage was read to keep new artifacts 14 days or less", text);
    }
}
