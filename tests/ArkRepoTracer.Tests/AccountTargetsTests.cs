using System.Globalization;
using System.Text;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

/// <summary>
/// With access that reads the account's bill, the look goes past the repository it was asked about: the account's other
/// repositories holding the most artifact storage are read, the storage is pinned down to the artifact and the package,
/// how long each is kept is told, and the lexicon's recommendations are filled in with this account's own names and
/// dates. On 5 December 2026 at noon, on GitHub Free; the latest whole day on the bill is 4 December.
/// </summary>
public class AccountTargetsTests
{
    private static readonly UsageLexicon Lexicon = new(NullLogger<UsageLexicon>.Instance);
    private const string FreeUser = """{"login":"acme","plan":{"name":"free","space":976562499,"private_repos":9999,"collaborators":0},"disk_usage":12345}""";
    private const long Gib = 1024L * 1024 * 1024;

    private static string Bill(params (string Date, string Sku, double GbHours, string Repo)[] lines)
    {
        var items = lines.Select(l => string.Create(CultureInfo.InvariantCulture,
            $$"""{"date":"{{l.Date}}T00:00:00Z","product":"{{l.Sku.Split('_')[0]}}","sku":"{{l.Sku}}","quantity":{{l.GbHours}},"unitType":"GigabyteHours","grossAmount":0.1,"discountAmount":0.1,"netAmount":0,"repositoryName":"{{l.Repo}}"}"""));
        return $$"""{"usageItems":[{{string.Join(",", items)}}]}""";
    }

    /// <summary>
    /// acme/api holds most of the artifact storage (written once by its bare name, as GitHub writes some lines), growing
    /// from 10 GB held on the 1st to 15 GB on the 4th. acme/app, the repository looked at, holds 4 then 5 GB. Three more
    /// lines name what must never go into a path: not a repository name, another owner's, and one too small to look at.
    /// acme/lib holds the Packages storage, 5 then 10 GB.
    /// </summary>
    internal static string AccountBill => Bill(
        ("2026-12-01", "actions_storage", 240, "api"),
        ("2026-12-04", "actions_storage", 360, "acme/api"),
        ("2026-12-01", "actions_storage", 96, "acme/app"),
        ("2026-12-04", "actions_storage", 120, "acme/app"),
        ("2026-12-04", "actions_storage", 60, "../x"),
        ("2026-12-04", "actions_storage", 50, "evil/other"),
        ("2026-12-04", "actions_storage", 10, "acme/tiny"),
        ("2026-12-01", "packages_storage", 120, "acme/lib"),
        ("2026-12-04", "packages_storage", 240, "acme/lib"));

    /// <summary>
    /// acme/api's artifacts: two fresh 1 GB builds kept 90 days, a 1 GB nightly nothing has uploaded since October, and
    /// a 100 MB coverage report nothing has uploaded since November, which expires on 9 December.
    /// </summary>
    internal const string ApiArtifacts = """
        {"total_count":5,"artifacts":[
          {"id":11,"name":"build-9001","size_in_bytes":1073741824,"expired":false,"created_at":"2026-12-04T00:00:00Z","expires_at":"2027-03-04T00:00:00Z","workflow_run":{"id":1}},
          {"id":12,"name":"build-9002","size_in_bytes":1073741824,"expired":false,"created_at":"2026-12-03T00:00:00Z","expires_at":"2027-03-03T00:00:00Z","workflow_run":{"id":2}},
          {"id":13,"name":"nightly-501","size_in_bytes":536870912,"expired":false,"created_at":"2026-10-10T00:00:00Z","expires_at":"2027-01-08T00:00:00Z","workflow_run":{"id":3}},
          {"id":14,"name":"nightly-502","size_in_bytes":536870912,"expired":false,"created_at":"2026-10-09T00:00:00Z","expires_at":"2027-01-07T00:00:00Z","workflow_run":{"id":4}},
          {"id":15,"name":"coverage-7","size_in_bytes":104857600,"expired":false,"created_at":"2026-11-09T00:00:00Z","expires_at":"2026-12-09T00:00:00Z","workflow_run":{"id":5}}
        ]}
        """;

    public const string ApiArtifactsPath = "/repos/acme/api/actions/artifacts?per_page=100&page=1";
    public const string ApiRetentionPath = "/repos/acme/api/actions/permissions/artifact-and-log-retention";

    /// <summary>
    /// The account-wide look, with a classic token reading the plan, the bill and the packages. acme/lib's npm packages
    /// lib-core (3 versions, all read, the oldest from March 2024) and lib-old (2); web, a private npm package of the
    /// public repository acme/web, with 40; and a free container of acme/app with 500.
    /// </summary>
    internal static async Task<(UsageSnapshot Look, UsageRig Rig)> AccountWide(string? ownerKey = null, string apiRetention = """{"days":90,"maximum_allowed_days":400}""",
        string apiArtifacts = ApiArtifacts, string? bill = null)
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On("/user", FreeUser).On(UsageRig.BillPath, bill ?? AccountBill)
             .On(ApiArtifactsPath, apiArtifacts)
             .On(ApiRetentionPath, apiRetention);
            UsageRig.NoPackages(g);
            g.On(UsageRig.PackagesList("/users/acme", "npm"), """
                [{"name":"web","visibility":"private","version_count":40,"repository":{"full_name":"acme/web","private":false}},
                 {"name":"lib-old","visibility":"private","version_count":2,"repository":{"full_name":"acme/lib","private":true}},
                 {"name":"lib-core","visibility":"private","version_count":3,"repository":{"full_name":"acme/lib","private":true}}]
                """)
             .On(UsageRig.PackagesList("/users/acme", "container"), """[{"name":"app-image","visibility":"private","version_count":500,"repository":{"full_name":"acme/app","private":true}}]""")
             .On("/users/acme/packages/npm/lib-core/versions?per_page=100&state=active", """
                [{"id":3,"name":"1.2.0","created_at":"2026-11-30T00:00:00Z"},{"id":2,"name":"1.1.0","created_at":"2025-06-01T00:00:00Z"},{"id":1,"name":"1.0.0","created_at":"2024-03-04T00:00:00Z"}]
                """);
        }, "repo, user, read:packages");
        var look = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(91)), ownerKey);
        return (look, rig);
    }

    // ---------- the account's other repositories ----------

    [Fact]
    public async Task With_the_bill_the_accounts_heaviest_other_repository_is_read_and_nothing_the_bill_names_otherwise()
    {
        var (look, rig) = await AccountWide();

        var api = Assert.Single(look.AccountRepos);
        Assert.Equal("acme/api", api.FullName);
        Assert.Equal(600, api.ActionsGbHours);
        Assert.NotNull(api.Artifacts);
        Assert.Equal(new RetentionFacts(90, 400), api.Retention);
        Assert.Null(api.Note);
        Assert.Equal(AskState.Got, look.Asks.Single(a => a.Key == "account-repos").State);
        Assert.Contains(ApiArtifactsPath, rig.Paths);
        Assert.Contains(ApiRetentionPath, rig.Paths);
        // Not a repository name, another owner's, too small: none of them is ever asked about.
        Assert.DoesNotContain(rig.Paths, p => p.Contains("..", StringComparison.Ordinal) || p.Contains("%2E", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(rig.Paths, p => p.Contains("evil", StringComparison.Ordinal) || p.Contains("tiny", StringComparison.Ordinal));
        Assert.True(look.Calls <= PlanUsageService.MaxCalls);
        // The repository looked at has its own setting read too.
        Assert.Equal(new RetentionFacts(90, 400), look.Retention);
    }

    [Fact]
    public void At_most_three_repositories_are_picked_the_largest_first_each_holding_enough_and_the_repository_looked_at_left_out()
    {
        var bill = new BillingFacts(2026, 12, [])
        {
            ByRepository =
            [
                new RepoUsage("acme/app", "actions-storage", 900, 0, 0),   // the repository looked at: read already
                new RepoUsage("b", "actions-storage", 300, 0, 0),
                new RepoUsage("acme/c", "actions-storage", 200, 0, 0),
                new RepoUsage("acme/d", "actions-storage", 150, 0, 0),
                new RepoUsage("acme/e", "actions-storage", 100, 0, 0),
                new RepoUsage("acme/f", "actions-storage", 20, 0, 0),      // under 5%
                new RepoUsage("acme/lib", "packages-storage", 5000, 0, 0), // packages: not an artifact repository
            ],
        };
        var repo = new RepoFacts("acme/app", true, "private", false, false, 1, "acme", false, "main");

        var picks = PlanUsageService.AccountRepoPicks(bill, repo);

        Assert.Equal(["acme/b", "acme/c", "acme/d"], picks.Select(p => p.FullName));
        Assert.Equal(PlanUsageService.AccountRepoReads, picks.Count);
    }

    [Theory]
    [InlineData("app", "acme/app")]
    [InlineData("acme/app", "acme/app")]
    [InlineData("ACME/App.Web-2", "ACME/App.Web-2")]
    [InlineData("other/app", null)]
    [InlineData("../x", null)]
    [InlineData("acme/a b", null)]
    [InlineData("acme/..", null)]
    [InlineData("acme/app?x=1", null)]
    public void Only_the_owners_own_repositories_with_valid_names_go_into_a_path(string named, string? expected)
    {
        Assert.Equal(expected, PlanUsageService.FullNameOf(named, "acme"));
    }

    [Fact]
    public async Task Without_the_bill_no_other_repository_is_read()
    {
        var (look, rig) = await UsageFindingsTests.OwnerLike();

        Assert.Empty(look.AccountRepos);
        Assert.DoesNotContain(look.Asks, a => a.Key == "account-repos");
        Assert.All(rig.Paths.Where(p => p.StartsWith("/repos/", StringComparison.Ordinal)), p => Assert.StartsWith("/repos/acme/app", p));
    }

    [Fact]
    public async Task Without_access_the_retention_setting_is_not_asked_and_says_what_it_needs()
    {
        var rig = new UsageRig(g => { UsageRig.Account(g); g.On("/repos/acme/app", UsageRig.PublicRepo); });

        var look = await rig.LookAsync(null);

        var ask = look.Asks.Single(a => a.Key == "retention");
        Assert.Equal(AskState.Locked, ask.State);
        Assert.Equal(PlanUsageService.NeedsRetention, ask.Needs);
        Assert.Null(look.Retention);
        Assert.False(rig.GitHub.Asked(UsageRig.RetentionPath));
    }

    [Fact]
    public async Task A_retention_setting_github_will_not_show_is_told_as_refused_with_what_it_asks_for()
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On(UsageRig.RetentionPath, """{"message":"Not Found"}""", 404);
        }, "repo, user");

        var refused = await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(92)));

        var ask = refused.Asks.Single(a => a.Key == "retention");
        Assert.Equal(AskState.Refused, ask.State);
        Assert.Contains("repo scope", ask.Note);
        Assert.Null(refused.Retention);
    }

    // ---------- where the storage is ----------

    [Fact]
    public async Task The_bill_shows_what_each_repository_held_on_the_latest_whole_day_and_how_much_it_grew()
    {
        var (look, _) = await AccountWide();
        var reading = new UsageReading(look);

        Assert.Equal(new DateOnly(2026, 12, 4), reading.HeldNow!.Value.Day);
        Assert.Equal(new DateOnly(2026, 12, 1), reading.StartDay);
        var api = reading.StorageByRepository.Single(r => r.Repository is { } n && PlanUsageService.RepoMatches(n, "acme/api"));
        Assert.Equal(15, api.HeldGb!.Value, 6);
        Assert.Equal(10, api.StartGb!.Value, 6);
        var lib = reading.StorageByRepository.Single(r => r.Repository == "acme/lib");
        Assert.Equal(10, lib.HeldPackagesGb!.Value, 6);
        Assert.Equal(5, lib.StartPackagesGb!.Value, 6);
        // A repository with no line on the latest whole day held nothing that day.
        Assert.Equal(0, reading.StorageByRepository.Single(r => r.Repository == "acme/tiny").StartGb!.Value, 6);
    }

    [Fact]
    public async Task Artifacts_are_ranked_by_what_deleting_them_now_spares_and_the_ones_left_behind_are_marked()
    {
        var (look, _) = await AccountWide();
        var t = new UsageReading(look).Targets;

        // 600 of the 936 GB-hours of artifacts: its bare-named and full-named lines are one repository.
        Assert.Equal("acme/api", t.TopArtifactRepo!.Value.Name);
        Assert.Equal(600.0 / 936, t.TopArtifactRepo.Value.Share, 6);
        Assert.Equal("acme/api", t.TopArtifactRepoRead!.FullName);
        Assert.Equal(["build-#", "nightly-#", "coverage-#"], t.Artifacts.Select(a => a.Group.Pattern));
        Assert.False(t.Artifacts[0].Leftover);
        Assert.True(t.Artifacts[1].Leftover);
        Assert.True(t.Artifacts[2].Leftover);
        Assert.Equal(new DateTimeOffset(2027, 1, 8, 0, 0, 0, TimeSpan.Zero), t.Artifacts[1].Group.LastExpiry);
        // Two 1 GB builds with about 88 days left each: about 5.9 GB-months spared by deleting them now.
        Assert.InRange(t.Artifacts[0].SparedGbMonths, 5.8, 5.9);
        // Left alone: the 100 MB coverage report goes within a week, and nothing more within 30 days (the nightly goes in January).
        Assert.Equal(104857600, t.Expiry.In7Days);
        Assert.Equal(104857600, t.Expiry.In30Days);
        Assert.Equal(new DateTimeOffset(2027, 3, 4, 0, 0, 0, TimeSpan.Zero), t.Expiry.Last);
    }

    [Fact]
    public async Task Package_storage_is_named_by_repository_with_its_billed_packages_and_the_version_reads_go_there_first()
    {
        var (look, rig) = await AccountWide();
        var t = new UsageReading(look).Targets;

        var lib = Assert.Single(t.PackageRepos);
        Assert.Equal("acme/lib", lib.Repository);
        Assert.Equal(["lib-core", "lib-old"], lib.Packages.Select(p => p.Name));
        Assert.Equal(("acme/lib", 1.0), t.TopPackageRepo);
        Assert.Equal("lib-core", t.TopPackage!.Name);
        // Without the bill, web (40 versions) would rank first among the billed packages; with it, acme/lib's come first.
        Assert.Equal("/users/acme/packages/npm/lib-core/versions?per_page=100&state=active", rig.Paths.First(p => p.Contains("/versions?", StringComparison.Ordinal)));
        Assert.Equal(["lib-core", "lib-old", "web"], look.Packages!.Packages.Where(p => p.Metered).Select(p => p.Name));
    }

    // ---------- the recommendations, made for the account ----------

    [Fact]
    public async Task The_recommendations_name_the_accounts_own_repository_artifacts_package_and_dates()
    {
        var (look, _) = await AccountWide();
        var findings = UsageFindings.Evaluate(new UsageReading(look), Lexicon);

        Assert.Equal(["recommend.shared-storage-artifacts", "recommend.shared-storage-packages"], findings.Advice.Select(a => a.Entry.Id));
        var artifacts = findings.Advice[0];
        var text = artifacts.Text;
        Assert.Equal("acme/api", text.Values["top_artifact_repo"]);
        Assert.Equal("build-# (2 GB in 2 artifacts)", text.Values["largest_artifact"]);
        Assert.Equal("nightly-# (1 GB)", text.Values["leftover_artifact"]);
        Assert.Equal("8 January 2027", text.Values["leftover_artifact_until"]);
        Assert.Equal("90 days", text.Values["artifact_retention"]);
        Assert.Equal("100 MB", text.Values["expiring_week"]);
        Assert.Equal("1 January 2027", text.Values["reset_date"]);

        var delete = artifacts.Steps.Single(s => s.Resolution.Id == "artifacts.delete-existing");
        Assert.Equal("Delete the artifacts you no longer need, starting in acme/api", text.Plain(delete.Step.Do));
        var how = UsageLexicon.Inline(delete.Step.How, text).ToString();
        Assert.Contains("Open the Actions tab of <span class=\"yours\" title=\"From this look\">acme/api</span>", how);
        Assert.Contains("Go for <span class=\"yours\" title=\"From this look\">build-# (2 GB in 2 artifacts)</span> first", how);
        Assert.Contains("yet it stays until <span class=\"yours\" title=\"From this look\">8 January 2027</span>", how);
        var retention = artifacts.Steps.Single(s => s.Resolution.Id == "artifacts.repo-default-retention");
        Assert.Contains("lower the artifact and log retention from 90 days to 7 days", text.Plain(retention.Step.How));
        // Every value the artifacts advice uses was measured on this look.
        Assert.Equal(artifacts.Personal.Used, artifacts.Personal.Filled);

        var packages = findings.Advice[1];
        Assert.Contains("acme/lib holds 100% of it", packages.Text.Plain(packages.Steps[0].Step.How));
        Assert.Contains("lib-core is the first to check, with 3 versions.", packages.Text.Plain(packages.Steps[0].Step.How));
        Assert.Contains("Start with web:", packages.Text.Plain(packages.Steps.Single(s => s.Resolution.Id == "packages.make-public").Step.How));
        Assert.Contains("every version since 4 March 2024 is still stored", packages.Text.Plain(packages.Steps.Single(s => s.Resolution.Id == "packages.delete-old-versions-ui").Step.How));
    }

    [Fact]
    public async Task Where_a_value_was_not_measured_the_words_read_the_lexicons_own_and_say_how_many()
    {
        // The case like the owner's: no bill, so no repository is known to hold the storage.
        var (look, _) = await UsageFindingsTests.OwnerLike();
        var reading = new UsageReading(look);
        var values = UsageVariables.For(reading);
        var text = new AdviceText(values, Lexicon.Variables);

        Assert.False(values.ContainsKey("top_artifact_repo"));
        var entry = Lexicon.RecommendationsFor("storage.shared.over-plan").Single(r => r.For == "artifacts");
        var delete = entry.Steps.Single(s => s.Resolution == "artifacts.delete-existing");
        Assert.Equal("Delete the artifacts you no longer need, starting in the private repository with the most artifact storage", text.Plain(delete.Do));
        Assert.Contains("Go for the largest and oldest first, and anything whose workflow no longer uploads it: nothing uploads it any more, yet it stays until it expires.", text.Plain(delete.How));
    }

    [Fact]
    public async Task A_retention_read_short_leaves_out_the_steps_that_would_shorten_it()
    {
        // acme/api keeps new artifacts 7 days, and its newest were uploaded to be kept 7 days.
        const string ShortLived = """
            {"total_count":1,"artifacts":[{"id":21,"name":"build-1","size_in_bytes":1073741824,"expired":false,"created_at":"2026-12-04T00:00:00Z","expires_at":"2026-12-11T00:00:00Z","workflow_run":{"id":9}}]}
            """;
        var (look, _) = await AccountWide(apiRetention: """{"days":7,"maximum_allowed_days":400}""", apiArtifacts: ShortLived);
        var findings = UsageFindings.Evaluate(new UsageReading(look), Lexicon);

        var artifacts = findings.Advice.Single(a => a.Entry.For == "artifacts");
        Assert.DoesNotContain(artifacts.Steps, s => s.Resolution.Id is "artifacts.repo-default-retention" or "artifacts.set-retention-days");
        Assert.Contains(artifacts.Steps, s => s.Resolution.Id == "artifacts.delete-existing");

        // Where the look could not tell (the 90-day setting of the account-wide case), both stay.
        var (longer, _) = await AccountWide();
        var kept = UsageFindings.Evaluate(new UsageReading(longer), Lexicon).Advice.Single(a => a.Entry.For == "artifacts");
        Assert.Contains(kept.Steps, s => s.Resolution.Id == "artifacts.repo-default-retention");
        Assert.Contains(kept.Steps, s => s.Resolution.Id == "artifacts.set-retention-days");
    }

    [Fact]
    public async Task The_record_carries_the_advice_as_filled_in_the_targets_and_the_retention()
    {
        var (look, _) = await AccountWide();
        var reading = new UsageReading(look);
        var record = Encoding.UTF8.GetString(UsageRecord.Serialize(reading, UsageFindings.Evaluate(reading, Lexicon), Lexicon));

        Assert.Contains("\"record_version\": 2", record);
        Assert.Contains("Delete the artifacts you no longer need, starting in acme/api", record);
        Assert.Contains("\"top_artifact_repo\": \"acme/api\"", record);
        Assert.Contains("\"account_repositories\"", record);
        Assert.Contains("\"spared_gb_months\"", record);
        Assert.Contains("\"stays_until\"", record);
        Assert.Contains("\"retention\": {", record);
        Assert.DoesNotContain("{top_artifact_repo}", record);
        Assert.DoesNotContain(Fake.GitHubToken(91), record);
    }

    // ---------- the words themselves ----------

    [Fact]
    public void A_value_is_encoded_marked_as_the_looks_own_and_plain_inside_code()
    {
        var variables = Lexicon.Variables;
        var text = new AdviceText(new Dictionary<string, string> { ["top_artifact_repo"] = "<img src=x onerror=alert(1)>", ["artifact_retention"] = "90 days" }, variables);

        var html = UsageLexicon.Inline("Open {top_artifact_repo}, set `retention-days: {artifact_retention}`, then {top_package}.", text).ToString();

        Assert.DoesNotContain("<img", html);
        Assert.Contains("<span class=\"yours\" title=\"From this look\">&lt;img src=x onerror=alert(1)&gt;</span>", html);
        Assert.Contains("<code>retention-days: 90 days</code>", html);                       // in code: the value alone
        Assert.Contains("then the private package with the most versions.", html);           // not known: the lexicon's words
    }

    [Fact]
    public void As_written_each_variable_stays_visible_with_what_it_stands_for()
    {
        var html = UsageLexicon.Inline("Start in {top_artifact_repo}.", AdviceText.Written(Lexicon.Variables)).ToString();

        Assert.Contains("<span class=\"var\" title=\"", html);
        Assert.Contains(">{top_artifact_repo}</span>", html);
        Assert.Contains("Otherwise: “the private repository with the most artifact storage”", System.Net.WebUtility.HtmlDecode(html));
    }

    [Fact]
    public void A_value_is_never_read_as_a_variable_itself()
    {
        var text = new AdviceText(new Dictionary<string, string> { ["top_package"] = "{top_artifact_repo}" }, Lexicon.Variables);

        Assert.Equal("Open {top_artifact_repo}.", text.Plain("Open {top_package}."));
    }

    [Fact]
    public void Every_recommendation_reads_whole_with_every_value_and_with_none()
    {
        var all = new AdviceText(UsageVariables.Known.ToDictionary(v => v, v => "VALUE"), Lexicon.Variables);
        var none = new AdviceText(new Dictionary<string, string>(), Lexicon.Variables);

        foreach (var rec in Lexicon.Document!.Recommendations)
            foreach (var words in UsageLexicon.Texts(rec))
            {
                Assert.DoesNotContain("{", all.Plain(words));
                Assert.DoesNotContain("}", none.Plain(words));
                Assert.DoesNotContain("  ", none.Plain(words));
            }
    }

    [Fact]
    public void The_lexicon_declares_every_variable_the_app_fills_and_uses_them()
    {
        Assert.Equal(UsageVariables.Known.Order(StringComparer.Ordinal), Lexicon.Variables.Keys.Order(StringComparer.Ordinal));
        var used = Lexicon.Document!.Recommendations.SelectMany(r => AdviceText.Used(UsageLexicon.Texts(r))).ToHashSet();
        Assert.Contains("top_artifact_repo", used);
        Assert.Contains("top_package", used);
        Assert.Contains("artifact_retention", used);
    }
}
