using System.Text.Json;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

/// <summary>
/// The packages step of a look: one list per registry, the active versions of the first few, never a size made up,
/// inside the look's call budget; and storage by repository from the bill.
/// </summary>
public class PackagesTests
{
    private const string Scopes = "repo, user, read:packages";

    // Billed first, then private, then by versions: web-ui (npm, 40, of the public acme/site), Acme.Core (NuGet, 12);
    // then the private container app/api (30, free today); then the public tools (npm, 3) and worker (container, none).
    private const string Npm = """
        [{"id":1,"name":"web-ui","package_type":"npm","visibility":"private","version_count":40,"html_url":"https://github.com/users/acme/packages/npm/package/web-ui",
          "created_at":"2025-01-01T00:00:00Z","updated_at":"2026-12-01T00:00:00Z","repository":{"full_name":"acme/site","private":false,"archived":false}},
         {"id":2,"name":"tools","package_type":"npm","visibility":"public","version_count":3,"repository":{"full_name":"acme/app","private":true}}]
        """;
    private const string NuGet = """[{"id":3,"name":"Acme.Core","package_type":"nuget","visibility":"private","version_count":12,"repository":{"full_name":"acme/app","private":true}}]""";
    private const string Containers = """
        [{"id":4,"name":"app/api","package_type":"container","visibility":"private","version_count":30,"repository":{"full_name":"acme/app","private":true}},
         {"id":5,"name":"worker","package_type":"container","visibility":"public","version_count":0}]
        """;

    private const string WebUiVersions = """
        [{"id":11,"name":"1.3.0","created_at":"2026-12-01T00:00:00Z"},
         {"id":12,"name":"1.3.0-beta.1","created_at":"2026-11-20T00:00:00Z"},
         {"id":13,"name":"0.9.0","created_at":"2026-06-01T00:00:00Z"}]
        """;
    private const string ApiVersions = """
        [{"id":21,"name":"sha256:aa","created_at":"2026-12-04T00:00:00Z","metadata":{"package_type":"container","container":{"tags":[]}}},
         {"id":22,"name":"sha256:bb","created_at":"2026-11-01T00:00:00Z","metadata":{"package_type":"container","container":{"tags":["v1"]}}},
         {"id":23,"name":"sha256:cc","created_at":"2026-08-01T00:00:00Z","metadata":{"package_type":"container","container":{"tags":[]}}},
         {"id":24,"name":"sha256:dd","created_at":"2026-12-05T00:00:00Z","metadata":{"package_type":"container","container":{"tags":["latest"]}}}]
        """;
    private const string CoreVersions = """[{"id":31,"name":"2.0.0","created_at":"2026-01-01T00:00:00Z"},{"id":32,"name":"2.1.0","created_at":"2026-11-01T00:00:00Z"}]""";
    private const string ToolsVersions = """[{"id":41,"name":"1.0.0","created_at":"2026-10-01T00:00:00Z"}]""";

    private static string Versions(string type, string escapedName, string account = "/users/acme") =>
        $"{account}/packages/{type}/{escapedName}/versions?per_page=100&state=active";

    private static void Packages(FakeGitHub g, string account = "/users/acme")
    {
        UsageRig.NoPackages(g, account);
        g.On(UsageRig.PackagesList(account, "npm"), Npm)
         .On(UsageRig.PackagesList(account, "nuget"), NuGet)
         .On(UsageRig.PackagesList(account, "container"), Containers)
         .On(Versions("npm", "web-ui", account), WebUiVersions)
         .On(Versions("container", "app%2Fapi", account), ApiVersions)
         .On(Versions("nuget", "Acme.Core", account), CoreVersions)
         .On(Versions("npm", "tools", account), ToolsVersions);
    }

    [Fact]
    public async Task Each_registry_is_listed_once_and_the_first_packages_versions_are_read()
    {
        var token = Fake.GitHubToken(41);
        var rig = new UsageRig(g => { UsageRig.Account(g); Packages(g); }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, token));

        Assert.Equal(AskState.Got, look.Asks.Single(a => a.Key == "packages").State);
        // One list call per registry, on the users path, with the type and a page of 100.
        var lists = rig.Paths.Where(p => p.StartsWith("/users/acme/packages?", StringComparison.Ordinal)).ToList();
        Assert.Equal(PlanUsageService.PackageTypes.Select(t => $"/users/acme/packages?package_type={t}&per_page=100"), lists);
        // The versions of every package with any, in the ranking's order; the name escaped whole, so a/b reads a%2Fb.
        var versions = rig.Paths.Where(p => p.Contains("/versions?", StringComparison.Ordinal)).ToList();
        Assert.Equal([Versions("npm", "web-ui"), Versions("nuget", "Acme.Core"), Versions("container", "app%2Fapi"), Versions("npm", "tools")], versions);
        Assert.DoesNotContain(rig.Paths, p => p.Contains("/worker/", StringComparison.Ordinal));     // no versions, no call

        var p = look.Packages!;
        Assert.Equal(["web-ui", "Acme.Core", "app/api", "tools", "worker"], p.Packages.Select(x => x.Name));
        Assert.True(p.AllTypesRead);
        Assert.True(p.MeteredTypesRead);

        var web = p.Packages[0];
        Assert.Equal((3, 1, 1, 2, true), (web.Versions!.Read, web.Versions.OlderThan90Days, web.Versions.PreReleases, web.Versions.Last30Days, web.Versions.Truncated));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), web.Versions.Newest);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), web.Versions.Oldest);
        // A private package of a public repository: made public, it would be free.
        Assert.True(web.Private && web.Metered && web.RepositoryPublic == true);

        var api = p.Packages[2];
        Assert.True(api.IsContainer && !api.Metered);                                        // ghcr.io is free today
        Assert.Equal((4, 2, 1), (api.Versions!.Read, api.Versions.Untagged, api.Versions.OlderThan90Days));
        Assert.Equal(0, api.Versions.PreReleases);                                             // a container's digest is no pre-release

        Assert.Equal(look.Calls, rig.GitHub.Requests.Count);
        Assert.True(look.Calls <= PlanUsageService.MaxCalls);
        Assert.All(rig.GitHub.Requests, r => Assert.Equal("api.github.com", r.RequestUri!.Host));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(look));
    }

    [Fact]
    public async Task The_version_reads_go_to_the_billed_packages_before_free_container_images()
    {
        // Six private ghcr images with hundreds of versions each (free today), and one private npm package with 250 (billed).
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            UsageRig.NoPackages(g);
            var images = Enumerable.Range(1, 6).Select(i => new { name = $"image-{i}", visibility = "private", version_count = 300 + 100 * i });
            g.On(UsageRig.PackagesList("/users/acme", "container"), JsonSerializer.Serialize(images))
             .On(UsageRig.PackagesList("/users/acme", "npm"), """[{"name":"web-ui","visibility":"private","version_count":250}]""")
             .On(Versions("npm", "web-ui"), WebUiVersions);
            for (var i = 1; i <= 6; i++) g.On(Versions("container", $"image-{i}"), "[]");
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(54)));

        var p = look.Packages!;
        Assert.Equal("web-ui", p.Packages[0].Name);
        var versions = rig.Paths.Where(x => x.Contains("/versions?", StringComparison.Ordinal)).ToList();
        Assert.Equal(PlanUsageService.PackageVersionReads, versions.Count);
        Assert.Equal(Versions("npm", "web-ui"), versions[0]);
        Assert.NotNull(p.Packages[0].Versions);
        // So the checks that need a billed package's versions have them.
        var findings = UsageFindings.Evaluate(new UsageReading(look), new UsageLexicon(NullLogger<UsageLexicon>.Instance));
        Assert.NotEqual(SignalState.NotRead, findings.Signals.Single(x => x.Signal.Id == "pkg-prerelease-share").State);
    }

    [Fact]
    public async Task The_counts_feed_plan_health_and_no_size_is_made_up()
    {
        var rig = new UsageRig(g => { UsageRig.Account(g); Packages(g); }, Scopes);
        var reading = new UsageReading(await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(42))));

        Assert.Equal((3, 82, 2, 3, 1, (string?)null), reading.PackageCounts);
        var inputs = reading.HealthInputsWithPackages();
        Assert.Equal(3, inputs.PrivatePackages);
        Assert.Equal(82, inputs.PrivatePackageVersions);
        Assert.Equal(2, inputs.UntaggedVersions);
        Assert.Equal(3, inputs.VersionsOlderThan90Days);
        Assert.Equal(1, inputs.PrivatePackagesLinkedToPublicRepos);
        Assert.DoesNotContain("PrivatePackages", inputs.Reasons.Keys);

        // The bill measured no Packages storage, so there is no estimate: GitHub gives no size, and none is invented.
        Assert.All(reading.Snapshot.Packages!.Packages, x => Assert.Null(reading.EstimateGb(x)));
    }

    [Fact]
    public async Task An_estimate_comes_only_from_the_bill_as_the_packages_share_of_its_repositorys_versions()
    {
        // 216 GB-hours of Packages storage on acme/site over 108 hours: 2 GB on average, all of it web-ui's (the one billed package there).
        const string Bill = """{"usageItems":[{"date":"2026-12-02T00:00:00Z","product":"packages","sku":"packages_storage","quantity":216,"unitType":"GigabyteHours","grossAmount":0.05,"discountAmount":0.05,"netAmount":0,"repositoryName":"acme/site"}]}""";
        var rig = new UsageRig(g => { UsageRig.Account(g); Packages(g); g.On(UsageRig.BillPath, Bill); }, Scopes);
        var reading = new UsageReading(await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(43))));

        var packages = reading.Snapshot.Packages!.Packages;
        Assert.Equal(2.0, reading.EstimateGb(packages.Single(x => x.Name == "web-ui"))!.Value, 6);
        Assert.Null(reading.EstimateGb(packages.Single(x => x.Name == "app/api")));       // not billed: no estimate
        Assert.Null(reading.EstimateGb(packages.Single(x => x.Name == "Acme.Core")));     // its repository has no Packages storage on the bill
    }

    [Fact]
    public async Task An_organizations_packages_are_listed_on_the_orgs_path()
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On("/repos/acme/app", UsageRig.PrivateRepo.Replace("\"type\":\"User\"", "\"type\":\"Organization\""))
             .On("/orgs/acme", """{"login":"acme","plan":{"name":"team"}}""")
             .On("/organizations/acme/settings/billing/usage?year=2026&month=12", UsageRig.EmptyBill);
            Packages(g, "/orgs/acme");
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(44)));

        Assert.Equal(AskState.Got, look.Asks.Single(a => a.Key == "packages").State);
        Assert.Contains("/orgs/acme/packages?package_type=npm&per_page=100", rig.Paths);
        Assert.Contains(Versions("container", "app%2Fapi", "/orgs/acme"), rig.Paths);
        Assert.DoesNotContain(rig.Paths, p => p.StartsWith("/users/acme/packages", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_organizations_list_read_by_a_token_not_known_to_be_an_owners_says_whose_view_it_is()
    {
        // GitHub named the organization but not its plan (which it shows only to owners): the token may not see every package.
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On("/repos/acme/app", UsageRig.PrivateRepo.Replace("\"type\":\"User\"", "\"type\":\"Organization\""))
             .On("/orgs/acme", """{"login":"acme"}""")
             .On("/organizations/acme/settings/billing/usage?year=2026&month=12", UsageRig.EmptyBill);
            UsageRig.NoPackages(g, "/orgs/acme");
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(56)));
        var reading = new UsageReading(look);

        Assert.Contains("Listed as this token sees them", look.Asks.Single(a => a.Key == "packages").Note);
        Assert.NotNull(reading.PackagesHidden);
        Assert.Null(reading.PackageCounts.Private);                                             // none seen is not none
    }

    // ---------- when the packages are not asked for ----------

    [Theory]
    [InlineData("repo, user")]
    [InlineData("repo, user, read:org")]
    [InlineData("")]
    public async Task Without_read_packages_no_package_call_is_made(string scopes)
    {
        var rig = new UsageRig(g => { UsageRig.Account(g); Packages(g); }, scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(45)));

        var ask = look.Asks.Single(a => a.Key == "packages");
        Assert.Equal((AskState.Locked, "read:packages"), (ask.State, ask.Needs));
        Assert.DoesNotContain(rig.Paths, p => p.Contains("/packages", StringComparison.Ordinal));
        Assert.Null(look.Packages);
        Assert.Equal("needs read:packages", new UsageReading(look).PackagesReason);
    }

    [Fact]
    public async Task Write_packages_reads_them_too()
    {
        var rig = new UsageRig(g => { UsageRig.Account(g); Packages(g); }, "repo, user, write:packages");

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(46)));

        Assert.Equal(AskState.Got, look.Asks.Single(a => a.Key == "packages").State);
        Assert.True(PlanUsageService.ReadsPackages("repo, write:packages"));
        Assert.False(PlanUsageService.ReadsPackages(null));
        Assert.False(PlanUsageService.ReadsPackages("repo, delete:packages"));
    }

    [Fact]
    public async Task A_fine_grained_token_is_not_offered_the_packages_and_nothing_is_asked()
    {
        // GitHub does not let a fine-grained token read packages: asking could only be refused.
        var fineGrained = "github" + "_pat_" + Fake.Chars(82, 47);
        var rig = new UsageRig(g => { UsageRig.Account(g); Packages(g); });

        var look = await rig.LookAsync(new RepoCredential(null, fineGrained));

        var ask = look.Asks.Single(a => a.Key == "packages");
        Assert.Equal(AskState.NotOffered, ask.State);
        Assert.Contains("read:packages", ask.Note);
        Assert.Equal("fine-grained", look.TokenKind);
        Assert.DoesNotContain(rig.Paths, p => p.Contains("/packages", StringComparison.Ordinal));
        Assert.DoesNotContain(fineGrained, JsonSerializer.Serialize(look));
    }

    [Fact]
    public async Task Without_access_the_packages_are_locked_and_nothing_is_asked()
    {
        var rig = new UsageRig(g => { UsageRig.Account(g); g.On("/repos/acme/app", UsageRig.PublicRepo); Packages(g); });

        var look = await rig.LookAsync(null);

        var ask = look.Asks.Single(a => a.Key == "packages");
        Assert.Equal((AskState.Locked, GitHubAccess.NeedsPackages), (ask.State, ask.Needs));
        Assert.DoesNotContain(rig.Paths, p => p.Contains("/packages", StringComparison.Ordinal));
        Assert.Null(look.TokenKind);
    }

    [Theory]
    [InlineData("ghp_", "classic")]
    [InlineData("gho_", "oauth")]
    [InlineData("ghu_", "app")]
    [InlineData("github_pat_", "fine-grained")]
    [InlineData("x", "other")]
    public void The_kind_of_token_is_told_by_its_prefix_and_the_token_is_not_kept(string prefix, string kind)
    {
        var credential = new RepoCredential(null, prefix + Fake.Chars(36, 48));
        Assert.Equal(kind, PlanUsageService.KindOf(credential));
        Assert.Null(PlanUsageService.KindOf(null));
    }

    // ---------- the budget ----------

    [Fact]
    public void The_worst_case_fits_the_budget_it_had()
    {
        // 20 with the packages; the retention setting (1) and the account's three other repositories (2 each) make 27.
        // The budget was raised from 24 to 30 for them, and only access that reads the bill asks for the repositories.
        Assert.Equal(27, PlanUsageService.WorstCaseCalls);
        Assert.Equal(30, PlanUsageService.MaxCalls);
        Assert.True(PlanUsageService.WorstCaseCalls <= PlanUsageService.MaxCalls);
    }

    [Fact]
    public async Task A_busy_account_never_takes_more_than_the_budget()
    {
        // Two full pages of artifacts, a page of 100 packages in every registry, each with versions: the worst case.
        static string Artifacts(int page) => JsonSerializer.Serialize(new
        {
            total_count = 250,
            artifacts = Enumerable.Range(0, 100).Select(i => new { name = $"build-{page}-{i}", size_in_bytes = 1024, expired = false }),
        });
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On(UsageRig.ArtifactsPath, Artifacts(1)).On("/repos/acme/app/actions/artifacts?per_page=100&page=2", Artifacts(2));
            foreach (var type in PlanUsageService.PackageTypes)
            {
                var list = Enumerable.Range(0, 100).Select(i => new { name = $"{type}-pkg-{i}", visibility = "private", version_count = 1000 - i });
                g.On(UsageRig.PackagesList("/users/acme", type), JsonSerializer.Serialize(list));
                for (var i = 0; i < 100; i++) g.On(Versions(type, $"{type}-pkg-{i}"), "[]");
            }
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(49)));

        Assert.True(look.Calls <= PlanUsageService.MaxCalls, $"{look.Calls} calls");
        Assert.True(rig.GitHub.Requests.Count <= PlanUsageService.WorstCaseCalls, $"{rig.GitHub.Requests.Count} requests");
        Assert.Equal(PlanUsageService.PackageVersionReads, rig.Paths.Count(p => p.Contains("/versions?", StringComparison.Ordinal)));
        Assert.Equal(PlanUsageService.PackageTypes, look.Packages!.TypesFull);                 // a whole page: there may be more, and it says so
        Assert.Contains("there may be more", look.Asks.Single(a => a.Key == "packages").Note);
    }

    [Fact]
    public async Task A_rate_limit_answer_stops_the_look_asking()
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            Packages(g);
            g.On(UsageRig.PackagesList("/users/acme", "maven"), """{"message":"API rate limit exceeded"}""", 429);
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(50)));

        var paths = rig.Paths.ToList();
        Assert.EndsWith("package_type=maven&per_page=100", paths[^1]);                          // nothing after the answer that said stop
        var p = look.Packages!;
        Assert.Equal(["npm"], p.TypesRead);
        Assert.Contains("nuget", p.TypesNotRead);
        Assert.False(p.MeteredTypesRead);
        Assert.Contains("not listed", look.Asks.Single(a => a.Key == "packages").Note);
    }

    [Fact]
    public async Task A_rate_limit_on_the_first_list_is_told_as_one_never_as_a_permission_to_grant()
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            Packages(g);
            g.On(UsageRig.PackagesList("/users/acme", "npm"), """{"message":"You have exceeded a secondary rate limit. Please wait a few minutes before you try again."}""", 403);
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(55)));

        Assert.Single(rig.Paths, x => x.Contains("/packages", StringComparison.Ordinal));        // nothing more after the answer that said wait
        var ask = look.Asks.Single(a => a.Key == "packages");
        Assert.Equal(AskState.Skipped, ask.State);
        Assert.Null(ask.Needs);
        Assert.Contains("rate limit", ask.Note);
        var reason = new UsageReading(look).PackagesReason!;
        Assert.DoesNotContain("not granted", reason);
        Assert.DoesNotContain("read:packages", reason);
        // Any step: a rate limit is never a refusal.
        Assert.Equal(AskState.Skipped, PlanUsageService.Refusal("billing", "The bill", new ApiAnswer(429, null), "Plan: Read-only").State);
    }

    [Fact]
    public async Task A_refused_list_is_asked_once_and_says_what_to_grant()
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            Packages(g);
            g.On(UsageRig.PackagesList("/users/acme", "npm"), """{"message":"Resource not accessible"}""", 403);
        }, Scopes);

        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(51)));

        Assert.Single(rig.Paths, p => p.Contains("/packages", StringComparison.Ordinal));
        var ask = look.Asks.Single(a => a.Key == "packages");
        Assert.Equal(AskState.Refused, ask.State);
        Assert.Null(look.Packages);
    }

    // ---------- storage by repository ----------

    [Fact]
    public void Storage_by_repository_comes_from_the_bills_items_as_averages_so_far()
    {
        // 108 hours gone. acme/app: 324 GB-hours of artifacts (3 GB on average). acme/site: 54 GB-hours of packages. No
        // repository: 27 GB-hours of packages. old: half a GB-month of artifacts, 372 GB-hours of a 744-hour month.
        const string Bill = """
            {"usageItems":[
              {"date":"2026-12-01T00:00:00Z","product":"actions","sku":"actions_storage","quantity":216,"unitType":"GigabyteHours","grossAmount":0.07,"discountAmount":0.07,"netAmount":0,"repositoryName":"acme/app"},
              {"date":"2026-12-04T00:00:00Z","product":"actions","sku":"actions_storage","quantity":108,"unitType":"GigabyteHours","grossAmount":0.03,"discountAmount":0.03,"netAmount":0,"repositoryName":"acme/app"},
              {"date":"2026-12-04T00:00:00Z","product":"packages","sku":"packages_storage","quantity":54,"unitType":"GigabyteHours","grossAmount":0.02,"discountAmount":0.02,"netAmount":0,"repositoryName":"acme/site"},
              {"date":"2026-12-04T00:00:00Z","product":"packages","sku":"packages_storage","quantity":27,"unitType":"GigabyteHours","grossAmount":0.01,"discountAmount":0.01,"netAmount":0,"repositoryName":""},
              {"date":"2026-12-03T00:00:00Z","product":"actions","sku":"actions_storage_month","quantity":0.5,"unitType":"GigabyteMonths","grossAmount":0.12,"discountAmount":0.12,"netAmount":0,"repositoryName":"acme/old"},
              {"date":"2026-12-03T00:00:00Z","product":"actions","sku":"actions_linux","quantity":100,"unitType":"Minutes","grossAmount":0.6,"discountAmount":0.6,"netAmount":0,"repositoryName":"acme/app"}
            ]}
            """;
        var rig = new UsageRig(g => { UsageRig.Account(g); g.On(UsageRig.BillPath, Bill); });
        var reading = new UsageReading(rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(52))).GetAwaiter().GetResult());

        var rows = reading.StorageByRepository;
        Assert.Equal(["acme/old", "acme/app", "acme/site", null], rows.Select(r => r.Repository));     // most GB-hours first
        var app = rows.Single(r => r.Repository == "acme/app");
        Assert.True(app.IsThis);
        Assert.Equal(324, app.ActionsGbHours, 6);
        Assert.Equal(3.0, app.ActionsGb, 6);
        Assert.Equal(0, app.PackagesGb);
        var old = rows.Single(r => r.Repository == "acme/old");
        Assert.Equal(0.5 * 744, old.ActionsGbHours, 6);                                          // a GB-month is the month's hours
        Assert.Equal(54 / 108.0, rows.Single(r => r.Repository == "acme/site").PackagesGb, 6);
        Assert.Equal(27 / 108.0, rows.Single(r => r.Repository is null).PackagesGb, 6);         // packages linked to no repository
        Assert.Equal(1.0, rows.Sum(r => r.Share), 6);
        Assert.Equal(324 / (324 + 54 + 27 + 372.0), app.Share, 6);
        Assert.DoesNotContain(rows, r => r.Repository == "acme/app" && r.TotalGb > 3.0001);   // compute minutes are not storage

        // The latest whole day before today: 4 December, 108 GB-hours of artifacts and 81 of packages.
        var held = reading.HeldNow!.Value;
        Assert.Equal(new DateOnly(2026, 12, 4), held.Day);
        Assert.Equal((108 / 24.0, 81 / 24.0), (held.ActionsGb, held.PackagesGb));
    }

    [Fact]
    public void Without_the_bill_there_is_no_storage_by_repository()
    {
        var rig = new UsageRig(g => { UsageRig.Account(g); g.On(UsageRig.BillPath, """{"message":"Not Found"}""", 404); });
        var reading = new UsageReading(rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(53))).GetAwaiter().GetResult());

        Assert.Empty(reading.StorageByRepository);
        Assert.Null(reading.HeldNow);
    }
}
