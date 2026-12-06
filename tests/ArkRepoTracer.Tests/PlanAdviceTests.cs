using System.Globalization;
using System.Text;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArkRepoTracer.Tests;

/// <summary>
/// What to do about a meter Plan health finds over or close: the lexicon's recommendation for it, its steps as they
/// apply to the look, and the look's own facts in plain words. On 5 December at noon (108 of 744 hours gone), on GitHub
/// Free (500 MB of shared storage).
/// </summary>
public class PlanAdviceTests
{
    private static readonly UsageLexicon Lexicon = new(NullLogger<UsageLexicon>.Instance);

    private const string FreeUser = """{"login":"acme","plan":{"name":"free","space":976562499,"private_repos":9999,"collaborators":0},"disk_usage":12345}""";

    /// <summary>A bill of storage lines: GB-hours this month, by SKU and repository, nothing billed.</summary>
    private static string Bill(params (string Sku, double GbHours, string Repo)[] lines)
    {
        var items = lines.Select(l => string.Create(CultureInfo.InvariantCulture,
            $$"""{"date":"2026-12-02T00:00:00Z","product":"{{l.Sku.Split('_')[0]}}","sku":"{{l.Sku}}","quantity":{{l.GbHours}},"unitType":"GigabyteHours","grossAmount":0.1,"discountAmount":0.1,"netAmount":0,"repositoryName":"{{l.Repo}}"}"""));
        return $$"""{"usageItems":[{{string.Join(",", items)}}]}""";
    }

    /// <summary>A look on GitHub Free with the bill given, read with access to the bill and the packages.</summary>
    /// <param name="publicRepoPackage">List a private npm package of the public repository acme/site.</param>
    internal static async Task<UsageSnapshot> Look(string bill, bool publicRepoPackage = false, string? ownerKey = null)
    {
        var rig = new UsageRig(g =>
        {
            UsageRig.Account(g);
            g.On("/user", FreeUser).On(UsageRig.BillPath, bill);
            UsageRig.NoPackages(g);
            if (publicRepoPackage)
                g.On(UsageRig.PackagesList("/users/acme", "npm"), """[{"name":"web-ui","visibility":"private","version_count":140,"repository":{"full_name":"acme/site","private":false}}]""")
                 .On("/users/acme/packages/npm/web-ui/versions?per_page=100&state=active", """[{"id":1,"name":"1.0.0","created_at":"2026-01-01T00:00:00Z"}]""");
        }, "repo, user, read:packages");
        return await rig.LookAsync(new RepoCredential(null, Fake.GitHubToken(84)), ownerKey);
    }

    /// <summary>
    /// Like the owner's case: everything on the meter is Actions artifacts, 5 GB on average against 0.49 GB, so 4.5 days
    /// have already used up what the month includes. acme/app holds 80% of it.
    /// </summary>
    internal static string ArtifactsMonthOver => Bill(("actions_storage", 432, "acme/app"), ("actions_storage", 108, "acme/site"));

    private static UsageFindings Evaluate(UsageSnapshot look) => UsageFindings.Evaluate(new UsageReading(look), Lexicon);

    /// <summary>Every step's anchor names the finding, and its resolution, that the look's page lists it under.</summary>
    private static void AnchorsPointAtTheirResolutions(UsageFindings findings, PlanAdvice advice)
    {
        foreach (var step in advice.Steps.Where(s => s.Anchor is not null))
        {
            var parts = step.Anchor!.TrimStart('f').Split("-r").Select(int.Parse).ToArray();
            Assert.Equal(step.Resolution.Id, findings.Findings[parts[0] - 1].Resolutions[parts[1] - 1].Resolution.Id);
        }
    }

    [Fact]
    public async Task All_artifacts_with_the_month_already_used_up_gets_the_artifacts_steps_and_how_to_get_through_the_month()
    {
        var look = await Look(ArtifactsMonthOver);
        var reading = new UsageReading(look);
        Assert.Equal("over", reading.Health.Status);

        var findings = UsageFindings.Evaluate(reading, Lexicon);

        var advice = Assert.Single(findings.Advice);
        Assert.Equal("recommend.shared-storage-artifacts", advice.Entry.Id);
        Assert.Equal(PlanHealthRuleBook.SharedStorage.Id, advice.Rule);
        Assert.Equal("bad", advice.Tone);
        Assert.Equal(["artifacts.delete-existing", "artifacts.repo-default-retention", "artifacts.set-retention-days", "artifacts.skip-on-pull-request",
            "billing.add-capped-budget", "billing.wait-for-reset"], advice.Steps.Select(s => s.Resolution.Id));
        // What the look shows: which half, where, and that this month is past saving.
        Assert.Contains("All 5 GB of the Actions and Packages storage is Actions artifacts: private packages take none of it.", advice.Facts);
        Assert.Contains("Start with acme/app (this repository): it holds 80% of the artifact storage, then acme/site (20%).", advice.Facts);
        Assert.Contains(advice.Facts, f => f.Contains("Holding 5 GB on average for the 4.5 days so far has already used that up") &&
                                           f.Contains("The count starts again on 1 January, in 27 days."));
        Assert.Contains(advice.Facts, f => f.Contains("'Artifact storage quota has been hit'"));      // nothing billed: blocked
        // Each step links to its resolution on the look's page, where its commands are filled in: deleting comes first.
        Assert.Equal("f1-r3", advice.Steps[0].Anchor);
        Assert.Equal("actions.storage.artifacts", findings.Findings[0].Problem.Id);
        AnchorsPointAtTheirResolutions(findings, advice);
        Assert.All(advice.Sources, s => Assert.StartsWith("https://", s.Url));
    }

    [Fact]
    public async Task Over_on_average_but_with_the_month_still_in_hand_says_by_when_and_leaves_out_the_budget()
    {
        // 2 GB on average: past 0.49 GB, yet 4.5 days of it are not yet the whole month's allowance.
        var findings = Evaluate(await Look(Bill(("actions_storage", 216, "acme/app"))));

        var advice = Assert.Single(findings.Advice);
        Assert.Equal("recommend.shared-storage-artifacts", advice.Entry.Id);
        Assert.DoesNotContain(advice.Steps, s => s.Step.When == "month-over");
        Assert.Contains(advice.Facts, f => f.Contains("At 2 GB that is used up around 8 December: clean up before then and this month can still end inside it."));
        Assert.Contains("All of the artifact storage is in acme/app (this repository).", advice.Facts);
        Assert.DoesNotContain(advice.Facts, f => f.Contains("quota has been hit"));
    }

    [Fact]
    public async Task Packages_holding_the_storage_get_the_packages_steps_once_with_making_public_where_the_code_is_public()
    {
        // 4 GB of packages in acme/site and 0.5 GB of artifacts: the packages half, past three quarters. The Packages
        // storage rule is over too, and points at the same recommendation, which is given once.
        var findings = Evaluate(await Look(Bill(("packages_storage", 432, "acme/site"), ("actions_storage", 54, "acme/app")), publicRepoPackage: true));

        var advice = Assert.Single(findings.Advice);
        Assert.Equal("recommend.shared-storage-packages", advice.Entry.Id);
        Assert.Equal(["packages.find-the-culprit", "packages.make-public", "packages.delete-old-versions-ui", "packages.retention-workflow",
            "packages.publish-on-release-only", "billing.add-capped-budget", "billing.wait-for-reset"], advice.Steps.Select(s => s.Resolution.Id));
        Assert.Contains("Private packages hold 4 GB of the 4.5 GB (89%), Actions artifacts the other 0.5 GB.", advice.Facts);
        Assert.Contains("All of the package storage is in acme/site.", advice.Facts);
        AnchorsPointAtTheirResolutions(findings, advice);
    }

    [Fact]
    public async Task Without_a_private_package_of_a_public_repository_making_packages_public_is_not_suggested()
    {
        var findings = Evaluate(await Look(Bill(("packages_storage", 432, "acme/site"))));

        var advice = Assert.Single(findings.Advice);
        Assert.Equal("recommend.shared-storage-packages", advice.Entry.Id);
        Assert.DoesNotContain(advice.Steps, s => s.Resolution.Id == "packages.make-public");
    }

    [Fact]
    public async Task Both_halves_large_get_both_the_larger_first_and_no_step_twice()
    {
        // Artifacts 2 GB (57%), packages 1.5 GB (43%).
        var findings = Evaluate(await Look(Bill(("actions_storage", 216, "acme/app"), ("packages_storage", 162, "acme/site"))));

        Assert.Equal(["recommend.shared-storage-artifacts", "recommend.shared-storage-packages"], findings.Advice.Select(a => a.Entry.Id));
        var (artifacts, packages) = (findings.Advice[0], findings.Advice[1]);
        Assert.Contains(artifacts.Facts, f => f.EndsWith("Both halves need work, the larger first.", StringComparison.Ordinal));
        Assert.Contains(artifacts.Steps, s => s.Resolution.Id == "billing.add-capped-budget");
        // The second says only where its half is: the meter, the month and the budget were said once, above.
        Assert.Equal(["All of the package storage is in acme/site."], packages.Facts);
        Assert.DoesNotContain(packages.Steps, s => s.Step.When == "month-over");
        Assert.Empty(artifacts.Steps.Select(s => s.Resolution.Id).Intersect(packages.Steps.Select(s => s.Resolution.Id)));
    }

    [Fact]
    public async Task On_track_or_without_the_bill_there_is_nothing_to_do()
    {
        var onTrack = Evaluate(await Look(Bill(("actions_storage", 10, "acme/app"))));
        Assert.Equal("on-track", new UsageReading(await Look(Bill(("actions_storage", 10, "acme/app")))).Health.Status);
        Assert.Empty(onTrack.Advice);

        var (noBill, _) = await UsageFindingsTests.OwnerLike();
        Assert.Empty(Evaluate(noBill).Advice);
    }

    [Fact]
    public async Task The_record_carries_the_advice_with_its_lexicon_ids()
    {
        var look = await Look(ArtifactsMonthOver);
        var reading = new UsageReading(look);
        var findings = UsageFindings.Evaluate(reading, Lexicon);

        var record = Encoding.UTF8.GetString(UsageRecord.Serialize(reading, findings, Lexicon));

        Assert.Contains("\"plan_advice\"", record);
        Assert.Contains("\"recommend.shared-storage-artifacts\"", record);
        Assert.Contains("\"plan.shared-storage\"", record);
        Assert.Contains("\"artifacts.delete-existing\"", record);
    }

    [Fact]
    public void Every_meter_of_plan_health_points_at_a_problem_of_the_lexicon_and_storage_has_its_recommendations()
    {
        Assert.True(Lexicon.IsValid);
        foreach (var rule in PlanHealthRuleBook.Rules.Where(r => r.IsCheck))
        {
            Assert.NotNull(rule.Problem);
            Assert.True(Lexicon.Problems.ContainsKey(rule.Problem!), rule.Id);
        }
        Assert.All(PlanHealthRuleBook.Rules.Where(r => !r.IsCheck), r => Assert.Null(r.Problem));
        Assert.Equal(["artifacts", "packages"], Lexicon.RecommendationsFor(PlanHealthRuleBook.SharedStorage.Problem!).Select(r => r.For));
    }
}
