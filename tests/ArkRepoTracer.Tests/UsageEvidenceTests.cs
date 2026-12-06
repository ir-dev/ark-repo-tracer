using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

/// <summary>
/// The findings claim only what the look measured: a command that deletes names only what its resolution's own check
/// found, a fork's commands never name the repository traced, a package list that may leave packages out never proves
/// there are none, and the bill is read as GitHub counts it (whole days, gross compute with its free minutes, no
/// projection from one early build).
/// </summary>
public class UsageEvidenceTests
{
    private static readonly UsageLexicon Lexicon = new(NullLogger<UsageLexicon>.Instance);

    private static readonly DateTimeOffset FifthAtNoon = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyList<string> AllTypes = PlanUsageService.PackageTypes;

    /// <summary>A look at the private repository acme/app, built by hand: what a test gives it, and nothing else.</summary>
    private static UsageSnapshot Look(DateTimeOffset? at = null, PackagesFacts? packages = null, BillingFacts? billing = null, string? login = "acme",
        bool org = false, bool fork = false, string? plan = "pro") => new()
    {
        Id = "look",
        OwnerKey = "owner",
        Repo = UsageRig.Repo(),
        At = at ?? FifthAtNoon,
        Access = "token",
        Facts = new RepoFacts("acme/app", true, "private", false, fork, 2048, "acme", org, "main"),
        Asks = [],
        TokenLogin = org ? null : login,
        Plan = plan is null ? null : new PlanFacts(plan, GitHubPlans.FromApiName(plan, org), null, null, null, null),
        Billing = billing,
        Packages = packages,
    };

    private static PackageFacts Package(string type, string name, int versions, string? repository = "acme/app", bool archived = false,
        DateTimeOffset? updated = null, string visibility = "private", PackageVersionFacts? read = null) =>
        new(type, name, visibility, versions, repository, repository is null ? null : false, repository is null ? null : archived,
            new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), updated ?? new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), null, read);

    private static PackagesFacts Listed(params PackageFacts[] packages) => new(packages, AllTypes, [], []);

    private static BillingFacts Bill(params RepoUsage[] rows) => new(2026, 12, []) { ByRepository = rows };

    private static UsageFindings Evaluate(UsageSnapshot look) => UsageFindings.Evaluate(new UsageReading(look), Lexicon);

    private static SignalReading Signal(UsageFindings f, string id) => f.Signals.Single(s => s.Signal.Id == id);

    private static FindingResolution Resolution(UsageFindings f, string problem, string id) =>
        f.Findings.Single(x => x.Problem.Id == problem).Resolutions.Single(r => r.Resolution.Id == id);

    // ---------- a command that deletes names only what its resolution's own check found ----------

    // A private NuGet package published every day from a live repository, with 400 versions; and a small one of an archived repository.
    private static readonly PackageFacts Busy = Package("nuget", "Acme.Core", 400);
    private static readonly PackageFacts Archived = Package("nuget", "Old.Lib", 5, "acme/old", archived: true, updated: new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void A_whole_package_delete_names_only_a_package_of_an_archived_or_dormant_repository()
    {
        var findings = Evaluate(Look(packages: Listed(Busy, Archived)));

        Assert.Contains(findings.Findings, f => f.Problem.Id == "packages.storage.excessive");
        var archived = Resolution(findings, "packages.storage.excessive", "packages.delete-archived-repo-packages");
        var delete = archived.Commands.Single(c => c.Destructive);
        Assert.Equal("gh api -X DELETE \"/users/acme/packages/nuget/Old.Lib\"", delete.Code.Trim());
        Assert.All(archived.Commands, c => Assert.DoesNotContain("Acme.Core", c.Code));

        // Nowhere on the page is the live package's whole-package delete filled in.
        Assert.DoesNotContain(findings.Findings.SelectMany(f => f.Resolutions).SelectMany(r => r.Commands),
            c => c.Destructive && c.Code.Contains("/packages/nuget/Acme.Core\"", StringComparison.Ordinal));
    }

    [Fact]
    public void With_no_package_of_an_archived_repository_the_whole_package_delete_is_left_to_fill_in()
    {
        var findings = Evaluate(Look(packages: Listed(Busy)));

        var archived = Resolution(findings, "packages.storage.excessive", "packages.delete-archived-repo-packages");
        var delete = archived.Commands.Single(c => c.Destructive);
        Assert.Contains("{package_api}", delete.Code);
        Assert.Contains(delete.Unfilled, u => u.Placeholder == "{package_api}");
        Assert.All(archived.Commands, c => Assert.DoesNotContain("Acme.Core", c.Code));     // its restore too
    }

    [Fact]
    public void A_destructive_command_names_a_package_only_where_its_resolution_has_a_rule_for_choosing_it()
    {
        var container = Package("container", "app/api", 900, read: new PackageVersionFacts(100, 0, 0, 0, 0, null, null, true));
        var findings = Evaluate(Look(packages: Listed(Busy, container)));
        string[] ruled = ["packages.delete-archived-repo-packages", "packages.delete-untagged-container-versions", "packages.delete-old-versions-api",
                          "packages.retention-workflow", "packages.delete-prerelease-versions"];

        var resolutions = findings.Findings.SelectMany(f => f.Resolutions).Where(r => !ruled.Contains(r.Resolution.Id)).ToList();
        Assert.NotEmpty(resolutions);
        foreach (var r in resolutions)
            foreach (var c in r.Commands.Where(c => c.Destructive))
            {
                var written = r.Resolution.Commands.Single(x => x.Label == c.Label).Code;
                if (written.Contains("{package}") || written.Contains("{package_api}"))
                    Assert.True(c.Code.Contains("{package}") || c.Code.Contains("{package_api}"), $"{r.Resolution.Id}: {c.Label}");
            }
        // The untagged-versions cleanup has a rule (a container whose versions read are untagged): none here, so its delete step names none.
        var untagged = findings.Findings.SelectMany(f => f.Resolutions).Where(r => r.Resolution.Id == "packages.delete-untagged-container-versions").ToList();
        Assert.All(untagged.SelectMany(r => r.Commands).Where(c => c.Destructive), c => Assert.DoesNotContain("app/api", c.Code));
    }

    [Fact]
    public void Old_versions_are_pruned_from_the_billed_package_that_keeps_the_most()
    {
        var findings = Evaluate(Look(packages: Listed(Busy, Archived)));

        var retention = Resolution(findings, "packages.storage.excessive", "packages.retention-workflow");
        Assert.Contains(retention.Commands, c => c.Destructive && c.Code.Contains("package-name: 'Acme.Core'", StringComparison.Ordinal));
    }

    // ---------- a fork's commands never name the repository traced ----------

    [Fact]
    public async Task Commands_for_a_dormant_fork_are_never_filled_in_with_the_repository_traced()
    {
        var (look, _) = await UsageFindingsTests.OwnerLike();
        Assert.False(look.Facts.Fork);

        var findings = UsageFindings.Evaluate(new UsageReading(look), Lexicon);

        var forks = findings.Findings.SelectMany(f => f.Resolutions).Where(r => r.Resolution.Id == "actions.disarm-dormant-fork-workflows").ToList();
        Assert.NotEmpty(forks);
        foreach (var r in forks)
            foreach (var c in r.Commands)
            {
                Assert.DoesNotContain("acme/app", c.Code);
                if (r.Resolution.Commands.Single(x => x.Label == c.Label).Code.Contains("{repo}", StringComparison.Ordinal)) Assert.Contains("{repo}", c.Code);
            }
        Assert.Contains(forks[0].Commands, c => c.Code.Contains("-X PUT \"/repos/{repo}/actions/permissions\" -F enabled=false", StringComparison.Ordinal));
        // The repository's own commands still are.
        Assert.Contains("/repos/acme/app/actions/artifacts", Resolution(findings, "actions.storage.artifacts", "artifacts.delete-existing").Commands[0].Code);
    }

    // ---------- a package list that may leave packages out ----------

    [Fact]
    public void A_listing_cut_short_says_the_checks_were_not_read_rather_than_clear()
    {
        var partial = new PackagesFacts([], ["npm", "maven"], [], ["rubygems", "docker", "nuget", "container"]);
        var findings = Evaluate(Look(packages: partial));

        foreach (var id in new[] { "pkg-version-count", "pkg-private-in-public-repo", "pkg-archived-repo", "pkg-no-private-metered", "shared-private-packages" })
        {
            var s = Signal(findings, id);
            Assert.Equal(SignalState.NotRead, s.State);
            Assert.Contains("not listed", s.Needs);
        }
        Assert.Contains("nuget", Signal(findings, "pkg-version-count").Needs);
        Assert.Null(new UsageReading(Look(packages: partial)).PackageCounts.Private);
    }

    [Fact]
    public void A_list_seen_through_another_accounts_token_never_proves_no_private_package()
    {
        var empty = Listed();
        // A collaborator's token on a personal owner's repository: GitHub lists only what the collaborator may see.
        var look = Look(packages: empty, login: "friend");
        var findings = Evaluate(look);

        var none = Signal(findings, "pkg-no-private-metered");
        Assert.Equal(SignalState.NotRead, none.State);
        Assert.Contains("@friend", none.Needs);
        Assert.Equal(SignalState.NotRead, Signal(findings, "shared-private-packages").State);
        Assert.Equal(SignalState.NotRead, Signal(findings, "pkg-version-count").State);
        Assert.NotEqual("artifacts", findings.Culprit);
        var counts = new UsageReading(look).PackageCounts;
        Assert.Null(counts.Private);
        Assert.Contains("@friend", counts.Reason);
        Assert.Null(new UsageReading(look).HealthInputsWithPackages().PrivatePackages);

        // An organization's list, with nothing to say the token is an owner's (only owners see the plan): the same.
        var org = Evaluate(Look(packages: empty, org: true, plan: null));
        Assert.Equal(SignalState.NotRead, Signal(org, "pkg-no-private-metered").State);
        Assert.Contains("Listed as this token sees them", Signal(org, "pkg-no-private-metered").Needs);

        // The owner's own view, or an organization owner's, can say none exists.
        Assert.Equal(SignalState.Bad, Signal(Evaluate(Look(packages: empty)), "pkg-no-private-metered").State);
        Assert.Equal(SignalState.Bad, Signal(Evaluate(Look(packages: empty, org: true, plan: "team")), "pkg-no-private-metered").State);
    }

    [Fact]
    public void Packages_storage_on_the_bill_means_a_list_with_no_billed_package_is_missing_some()
    {
        var bill = Bill(new RepoUsage("acme/site", "packages-storage", 216, 0.05m, 0));
        var findings = Evaluate(Look(packages: Listed(), billing: bill));

        var none = Signal(findings, "pkg-no-private-metered");
        Assert.Equal(SignalState.NotRead, none.State);
        Assert.Contains("The bill shows Packages storage", none.Needs);
        Assert.Equal(SignalState.NotRead, Signal(findings, "shared-private-packages").State);
    }

    // ---------- the bill, as GitHub counts it ----------

    [Fact]
    public void On_the_first_of_the_month_a_day_still_being_counted_is_not_taken_as_held()
    {
        // 06:00 UTC on 1 December: the bill has only today, 18 GB-hours of 3 GB held for six hours.
        var bill = Bill(new RepoUsage("acme/app", "actions-storage", 18, 0, 0)) with { StorageDays = [new DayStorage(new DateOnly(2026, 12, 1), 18, 0)] };
        var look = Look(at: new DateTimeOffset(2026, 12, 1, 6, 0, 0, TimeSpan.Zero), billing: bill);

        Assert.Null(new UsageReading(look).HeldNow);
        var held = Signal(Evaluate(look), "shared-held-now");
        Assert.Equal(SignalState.NotRead, held.State);
        Assert.Contains("no whole day", held.Needs);

        // From the 2nd, the 1st is a whole day.
        var later = Look(at: new DateTimeOffset(2026, 12, 2, 6, 0, 0, TimeSpan.Zero), billing: bill);
        Assert.Equal(new DateOnly(2026, 12, 1), new UsageReading(later).HeldNow!.Value.Day);
    }

    [Fact]
    public void Early_on_the_first_one_build_does_not_project_a_repository_past_the_allowance()
    {
        // 02:00 UTC on the 1st, a Free account: one CI run of ten cents.
        var bill = Bill(new RepoUsage("acme/app", "actions-compute", 16, 0.10m, 0));
        var findings = Evaluate(Look(at: new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero), billing: bill, plan: "free"));

        Assert.NotEqual(SignalState.Bad, Signal(findings, "compute-top-repo").State);
        Assert.DoesNotContain(findings.Findings, f => f.Tone == Tone.Bad && f.Problem.Id == "actions.compute.ahead-of-pace");

        // Mid-month the same share of the allowance, used that fast, still projects.
        var mid = Bill(new RepoUsage("acme/app", "actions-compute", 1000, 6m, 0));
        Assert.Equal(SignalState.Bad, Signal(Evaluate(Look(at: new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), billing: mid, plan: "free")), "compute-top-repo").State);
    }

    [Fact]
    public void Gross_compute_past_the_included_amount_with_nothing_billed_is_worth_watching_not_bad()
    {
        // A Free account's public CI: $25 counted, all of it free public-repository minutes.
        var free = Evaluate(Look(at: new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero), billing: Bill(new RepoUsage("acme/site", "actions-compute", 4000, 25m, 0)), plan: "free"));
        var pace = Signal(free, "compute-pace");
        Assert.Equal(SignalState.Warn, pace.State);
        Assert.Contains("Nothing billed", pace.Text);

        // Billed, it is past the allowance.
        var billed = Evaluate(Look(at: new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero), billing: Bill(new RepoUsage("acme/app", "actions-compute", 4000, 25m, 13m)), plan: "free"));
        Assert.Equal(SignalState.Bad, Signal(billed, "compute-pace").State);
    }

    [Fact]
    public void With_no_artifact_storage_the_artifacts_problem_is_not_raised_by_the_packages()
    {
        // A Pro account (1 GB shared): 3,000 GB-hours of private packages, no artifacts at all.
        var bill = Bill(new RepoUsage("acme/site", "packages-storage", 3000, 0.5m, 0.2m));
        var findings = Evaluate(Look(packages: Listed(Package("npm", "web-ui", 20, "acme/site")), billing: bill));

        var accrued = Signal(findings, "art-storage-accrued");
        Assert.Equal(SignalState.Clear, accrued.State);
        Assert.Contains("all packages", accrued.Text);
        Assert.Equal("packages", findings.Culprit);
        Assert.DoesNotContain(findings.Findings, f => f.Problem.Id == "actions.storage.artifacts");
        Assert.Contains(findings.Findings, f => f.Problem.Id == "packages.storage.excessive");
    }

    // ---------- an organization's billing commands ----------

    [Fact]
    public void An_organizations_billing_commands_point_at_the_organizations_endpoint()
    {
        var resolution = Lexicon.Resolutions["billing.wait-for-reset"];

        var org = UsageCommands.For(resolution, UsageCommands.Values(new CommandValues("acme", true, "acme/app")), Lexicon.Document!.Placeholders);
        var person = UsageCommands.For(resolution, UsageCommands.Values(new CommandValues("acme", false, "acme/app")), Lexicon.Document.Placeholders);

        Assert.Contains(org, c => c.Code.Contains("/organizations/acme/settings/billing/usage", StringComparison.Ordinal));
        Assert.DoesNotContain(org, c => c.Code.Contains("/users/acme/settings/billing", StringComparison.Ordinal));
        Assert.Contains(person, c => c.Code.Contains("/users/acme/settings/billing/usage", StringComparison.Ordinal));
        // Unfilled (the lexicon's page), the command is as written.
        Assert.Contains(UsageCommands.For(resolution, new Dictionary<string, string>(), Lexicon.Document.Placeholders),
            c => c.Code.Contains("/users/{owner}/settings/billing", StringComparison.Ordinal));
    }

    // ---------- a resolution that deletes does not read as reversible ----------

    [Fact]
    public void A_resolution_called_reversible_with_a_step_that_deletes_says_some_steps_cannot_be_undone()
    {
        Assert.Equal(("bad", "Some steps cannot be undone"), ResolutionView.Reversible("yes", deletes: true));
        Assert.Equal(("good", "Reversible"), ResolutionView.Reversible("yes", deletes: false));
        Assert.Equal(("fair", "Reversible within 30 days"), ResolutionView.Reversible("30-days", deletes: true));
        Assert.Equal(("bad", "Not reversible"), ResolutionView.Reversible("no", deletes: true));

        var move = Lexicon.Resolutions["packages.move-to-cloud-registry"];
        Assert.Equal("yes", move.Reversible);
        Assert.Contains(UsageCommands.For(move, new Dictionary<string, string>(), Lexicon.Document!.Placeholders), c => c.Destructive);
    }
}
