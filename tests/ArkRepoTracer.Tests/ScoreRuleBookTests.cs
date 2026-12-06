using System.Globalization;
using System.Reflection;
using System.Text.Json;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Controllers;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;

namespace ArkRepoTracer.Tests;

/// <summary>The ARK score's rule book: its shape, its arithmetic, and that the scorer is a pure function of its inputs.</summary>
public class ScoreRuleBookTests
{
    private const double MiB = 1024 * 1024;

    /// <summary>The worked example with every deduction taken away: every dimension measured in full and at 100.</summary>
    private static readonly ScoreInputs Clean = ScoreRuleBook.Example with
    {
        HasSecurityPolicy = true, HasDependencyBot = true, FixPct = 20, CiRunsRead = true, CiSuccessPct = 95, CiRuns = 40,
        ReworkPct = 10, BusFactor = 5, TopContributorPct = 40, MessageScore = 80, ChecklistPct = 90, ChecklistMissing = [],
        CodeCommitsWithTestsPct = 40,
    };

    private static Dimension Dim(ScoreCard card, string key) => card.Dimensions.Single(d => d.Key == key);

    // ---------------------------------------------------------------------------------------------------------------
    //  The book itself
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Rule_ids_are_unique_and_each_belongs_to_a_dimension_that_exists()
    {
        var ids = ScoreRuleBook.Rules.Select(r => r.Id).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ScoreRuleBook.Rules, r =>
        {
            Assert.Contains(ScoreRuleBook.Dimensions, d => d.Key == r.Dimension);
            Assert.StartsWith(r.Dimension + ".", r.Id);
            Assert.False(string.IsNullOrWhiteSpace(r.Source));
            Assert.False(string.IsNullOrWhiteSpace(r.Measures));
            Assert.NotEmpty(r.Bands);
        });
        Assert.All(ScoreRuleBook.Dimensions, d => Assert.Contains(ScoreRuleBook.Rules, r => r.Dimension == d.Key && r.IsCheck));
    }

    [Fact]
    public void Every_rule_field_is_in_the_list_once_and_the_list_holds_nothing_else()
    {
        var fields = typeof(ScoreRuleBook).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(ScoreRule))
            .Select(f => (ScoreRule)f.GetValue(null)!)
            .ToList();

        Assert.Equal(fields.Count, ScoreRuleBook.Rules.Count);
        Assert.All(fields, f => Assert.Single(ScoreRuleBook.Rules, r => ReferenceEquals(r, f)));
    }

    [Fact]
    public void Rules_are_listed_dimension_by_dimension_in_the_order_the_dimensions_are()
    {
        var order = ScoreRuleBook.Rules.Select(r => r.Dimension).Distinct().ToList();

        Assert.Equal(ScoreRuleBook.Dimensions.Select(d => d.Key), order);
    }

    [Fact]
    public void Nominal_weights_add_up_to_100_with_maintainability_at_10_and_footprint_at_5()
    {
        Assert.Equal(100, ScoreRuleBook.Dimensions.Sum(d => d.Weight));
        Assert.Equal(10, ScoreRuleBook.DimensionOf("maintainability").Weight);
        Assert.Equal(5, ScoreRuleBook.DimensionOf("footprint").Weight);
        Assert.Equal(8, ScoreRuleBook.Dimensions.Count);
    }

    [Fact]
    public void Grade_bands_run_downwards_to_0_and_every_score_gets_the_grade_of_its_band()
    {
        var froms = ScoreRuleBook.Grades.Select(g => g.From).ToList();
        Assert.Equal(froms.OrderByDescending(f => f), froms);
        Assert.Equal(0, froms[^1]);

        for (var score = 0; score <= 100; score++)
        {
            var expected = ScoreRuleBook.Grades.First(g => score >= g.From).Grade;
            Assert.Equal(expected, ScoreRuleBook.Grade(score));
            Assert.Equal(expected, ReportBuilder.GradeOf(score));
        }
    }

    [Fact]
    public void The_history_only_rule_lives_in_footprint_and_nowhere_else()
    {
        Assert.Equal("footprint", ScoreRuleBook.HistoryOnlyLargeFiles.Dimension);
        Assert.DoesNotContain(ScoreRuleBook.Rules, r => r.Dimension == "maintainability" && r.Label.Contains("history", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_budget_is_the_largest_deduction_and_a_rule_that_takes_nothing_is_a_note()
    {
        Assert.Equal(60, ScoreRuleBook.LiveCredentials.MaxPoints);       // −30 each, at most −60
        Assert.Equal(6, ScoreRuleBook.ConflictsInHistory.MaxPoints);     // 2 and 1 each, at most 6
        Assert.Equal(20, ScoreRuleBook.RevertRate.MaxPoints);
        Assert.Equal(15, ScoreRuleBook.CiSuccess.MaxPoints);
        Assert.False(ScoreRuleBook.ConventionalCommits.IsCheck);
        Assert.False(ScoreRuleBook.AiDeclared.IsCheck);
        Assert.False(ScoreRuleBook.LfsInUse.IsCheck);
        Assert.True(ScoreRuleBook.PackSize.IsCheck);
    }

    [Fact]
    public void Limitations_name_rules_that_exist()
    {
        Assert.NotEmpty(ScoreRuleBook.Limitations);
        Assert.All(ScoreRuleBook.Limitations, l =>
        {
            Assert.NotEmpty(l.Rules);
            Assert.All(l.Rules, id => Assert.NotNull(ScoreRuleBook.Find(id)));
        });
        // The exact limitations the rule book owes its readers.
        foreach (var rule in new[] { "resilience.solo-project", "craft.message-quality", "vitality.last-commit", "craft.checklist", "craft.stale-branches", "craft.pull-requests", "testing.tests-in-ci" })
            Assert.Contains(ScoreRuleBook.Limitations, l => l.Rules.Contains(rule));
    }

    [Fact]
    public void The_footprint_thresholds_are_the_ones_github_publishes()
    {
        Assert.Equal(GitHubPlans.RepoIdealGb, ScoreRuleBook.RepoIdealGb);
        Assert.Equal(GitHubPlans.RepoStrongGb, ScoreRuleBook.RepoStrongGb);
        Assert.Equal(GitHubPlans.FileWarnMiB, ScoreRuleBook.FileWarnMiB);
        Assert.Equal(GitHubPlans.FileBlockMiB, ScoreRuleBook.FileBlockMiB);
    }

    [Fact]
    public void The_changelog_ends_at_this_version_and_says_what_changed()
    {
        var last = ScoreRuleBook.Changelog[^1];

        Assert.Equal(ScoreRuleBook.Version, last.Version);
        Assert.Equal(Enumerable.Range(1, ScoreRuleBook.Version), ScoreRuleBook.Changelog.Select(c => c.Version));
        Assert.Contains("lent access", last.Change);
        Assert.Contains("none of which passed or failed", last.Change);
        var two = ScoreRuleBook.Changelog.Single(c => c.Version == 2);
        Assert.Contains("15 → 10", two.Change);
        Assert.Contains("away from zero", two.Change);
        Assert.Contains("not measured", two.Change);
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  Plan health is kept out
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void No_plan_rule_is_among_the_ark_rules_and_the_scorer_cannot_reach_one()
    {
        Assert.DoesNotContain(ScoreRuleBook.Rules, r => r.Id.StartsWith("plan.", StringComparison.Ordinal));
        Assert.DoesNotContain(ScoreRuleBook.Rules, r => r.Dimension == "plan");
        var members = typeof(ScoreRuleBook).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.DoesNotContain(members, f => f.FieldType == typeof(PlanRule) || f.FieldType == typeof(PlanHealthInputs));
        Assert.DoesNotContain(typeof(ScoreInputs).GetProperties(), p => p.Name.Contains("Billed") || p.Name.Contains("Plan") || p.Name.Contains("Included"));
        Assert.All(PlanHealthRuleBook.Rules, r => Assert.StartsWith("plan.", r.Id));
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  /method/score.json
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_rule_book_serves_as_json_with_every_rule_and_plan_health_apart()
    {
        var json = ScoreRuleBook.Json(new JsonSerializerOptions(ReportStore.Json) { WriteIndented = true });

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(ScoreRuleBook.Version, root.GetProperty("version").GetInt32());
        var rules = root.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Equal(ScoreRuleBook.Rules.Select(r => r.Id), rules);
        Assert.Equal(100, root.GetProperty("dimensions").EnumerateArray().Sum(d => d.GetProperty("weight").GetInt32()));
        var plan = root.GetProperty("planHealth").GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Equal(PlanHealthRuleBook.Rules.Select(r => r.Id), plan);
        Assert.DoesNotContain(rules, id => id!.StartsWith("plan.", StringComparison.Ordinal));
    }

    [Fact]
    public void The_method_pages_have_their_routes()
    {
        string? Route(string action) => typeof(HomeController).GetMethod(action)!.GetCustomAttribute<HttpGetAttribute>()!.Template;

        Assert.Equal("/method/score", Route(nameof(HomeController.ScoreMethod)));
        Assert.Equal("/method/score.json", Route(nameof(HomeController.ScoreMethodJson)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  The arithmetic
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_clean_repository_measured_in_full_scores_100_everywhere()
    {
        var card = ScoreRuleBook.Score(Clean);

        Assert.All(card.Dimensions, d =>
        {
            Assert.Equal(100, d.Score);
            Assert.Equal(1, d.Coverage);
            Assert.Equal(d.Weight, d.Effective);
            Assert.False(d.NotMeasured);
        });
        Assert.Equal(100, card.Overall);
        Assert.Equal(100, card.RawOverall);
        Assert.Empty(card.Unmeasured);
        Assert.Equal(card.Checks, card.Measured);
        Assert.Equal("high", card.Confidence);
        Assert.Empty(card.Actions);
    }

    [Fact]
    public void Fully_measured_a_dimension_scores_100_less_the_points_its_rules_took()
    {
        var x = Clean with { FixPct = 60, RevertPct = 4, QuickCorrectionPct = 6, BusFactor = 1, TopContributorPct = 85 };
        var card = ScoreRuleBook.Score(x);

        var rel = Dim(card, "reliability");
        Assert.Equal(100 - 15 - 12 - 5, rel.Score);
        Assert.Equal(rel.Rules.Sum(o => o.Points), 100 - rel.RawScore);
        var team = Dim(card, "resilience");
        Assert.Equal(100 - 35 - 10, team.Score);
        Assert.Contains(card.Actions, a => a.Title == "Spread knowledge of the code beyond one person" && a.Why.StartsWith("If Ada left", StringComparison.Ordinal));
    }

    [Fact]
    public void Rounding_takes_halves_away_from_zero()
    {
        Assert.Equal(85, ScoreRuleBook.Round(84.5));
        Assert.Equal(-85, ScoreRuleBook.Round(-84.5));
        Assert.Equal(0.13, ScoreRuleBook.Round(0.125, 2));

        // Vitality 40 (×10), Testing 40 (×15), Footprint 90 (×5), the rest 100: (10×60 + 15×60 + 5×10) ÷ 100 = 15.5 lost.
        var x = Clean with { DaysSinceLastCommit = 800, TestFiles = 0, LargeFilesAtHead = 1, LargestFileAtHead = "media/intro.mov", LargestFileAtHeadBytes = (long)(60 * MiB) };
        var card = ScoreRuleBook.Score(x);

        Assert.Equal(40, Dim(card, "vitality").Score);
        Assert.Equal(40, Dim(card, "testing").Score);
        Assert.Equal(90, Dim(card, "footprint").Score);
        Assert.Equal(84.5, card.RawOverall);
        Assert.Equal(85, card.Overall);      // to even, it would have been 84
        Assert.Equal("A", card.Grade);
    }

    [Fact]
    public void A_live_credential_caps_the_score_and_says_so()
    {
        var card = ScoreRuleBook.Score(Clean with { LiveCredentials = 1, CredentialsFound = 1 });

        Assert.Equal(70, Dim(card, "security").Score);
        Assert.Equal(94, card.RawOverall);
        Assert.Equal(ScoreRuleBook.LiveCredentialCap, card.Overall);
        Assert.True(card.Capped);
        Assert.StartsWith("A credential is live in the code", card.Verdict);
        Assert.Equal(1, card.Actions[0].Priority);

        var low = ScoreRuleBook.Score(Clean with { LiveCredentials = 2, CredentialsFound = 2, DaysSinceLastCommit = 800, TestFiles = 0, BusFactor = 1 });
        Assert.True(low.RawOverall < 69.5);
        Assert.False(low.Capped);
        Assert.Equal((int)ScoreRuleBook.Round(low.RawOverall), low.Overall);
    }

    [Fact]
    public void Ci_configured_with_no_runs_reported_is_not_measured_and_shrinks_reliability()
    {
        var card = ScoreRuleBook.Score(Clean with { CiRunsRead = false, FixPct = 40 });
        var rel = Dim(card, "reliability");

        var outcome = Assert.Single(rel.Rules, o => o.Rule == ScoreRuleBook.CiSuccess.Id);
        Assert.Equal(ScoreRuleBook.NotMeasured, outcome.State);
        Assert.Equal("the host did not report CI runs", outcome.Reason);
        var unmeasured = Assert.Single(card.Unmeasured);
        Assert.Equal(ScoreRuleBook.CiSuccess.Id, unmeasured.Rule);
        // Budgets: revert 20, fixes 15, quick corrections 10, conflicts at HEAD 15, in history 6, CI 20, CI success 15.
        Assert.Equal(Math.Round(86 / 101.0, 4), rel.Coverage);
        Assert.Equal(15, rel.Weight);
        Assert.Equal(Math.Round(15 * 86 / 101.0, 3), rel.Effective);
        // The gap is filled at the rate the measured checks lost points: 8 lost of 86 measured.
        Assert.Equal(Math.Round(100 - 8 * 101 / 86.0, 2), rel.RawScore);
        Assert.Equal(card.Checks - 1, card.Measured);
        Assert.Equal("medium", card.Confidence);
        Assert.Contains("1 check not measured", card.ConfidenceNote);
    }

    [Fact]
    public void The_reason_ci_runs_were_not_read_is_the_reason_the_rule_gives()
    {
        var card = ScoreRuleBook.Score(Clean with { CiRunsRead = false, CiRunsNote = "GitHub reports no completed workflow runs" });

        var outcome = Assert.Single(Dim(card, "reliability").Rules, o => o.Rule == ScoreRuleBook.CiSuccess.Id);
        Assert.Equal(ScoreRuleBook.NotMeasured, outcome.State);
        Assert.Equal("GitHub reports no completed workflow runs", outcome.Reason);
        Assert.Equal("GitHub reports no completed workflow runs", Assert.Single(card.Unmeasured).Reason);
    }

    [Theory]
    [InlineData(RepoProvider.GitHub, "GitHub Actions", null, "GitHub did not answer when asked for the runs")]
    [InlineData(RepoProvider.GitHub, "GitHub Actions", "GitHub reports no completed workflow runs", "GitHub reports no completed workflow runs")]
    [InlineData(RepoProvider.GitHub, "Travis CI", null, "runs are read only from GitHub Actions, and this repository's CI is Travis CI")]
    [InlineData(RepoProvider.GitLab, "GitLab CI", null, "GitLab did not answer when asked for the runs")]
    [InlineData(RepoProvider.Bitbucket, "Bitbucket Pipelines", null, "runs are read only for repositories on GitHub and GitLab")]
    public void Ci_runs_not_read_say_why_most_specific_first(RepoProvider provider, string system, string? answered, string expected) =>
        Assert.Equal(expected, ReportBuilder.CiUnread(provider, [system], answered));

    [Fact]
    public void Ci_success_of_a_repository_traced_with_lent_access_does_not_apply_whatever_that_access_could_read()
    {
        // Two visitors trace the same private repository: one lends a token that reads the runs, one a token that cannot.
        var reads = ScoreRuleBook.Score(Clean with { CiLentAccess = true, CiRunsRead = true, CiSuccessPct = 40, FixPct = 40 });
        var cannot = ScoreRuleBook.Score(Clean with { CiLentAccess = true, CiRunsRead = false, CiRunsNote = "GitHub did not answer when asked for the runs", FixPct = 40 });

        foreach (var card in new[] { reads, cannot })
        {
            var rel = Dim(card, "reliability");
            var outcome = Assert.Single(rel.Rules, o => o.Rule == ScoreRuleBook.CiSuccess.Id);
            Assert.Equal(ScoreRuleBook.NotApplicable, outcome.State);
            Assert.Equal(ScoreRuleBook.CiLentAccessReason, outcome.Reason);
            Assert.Equal(1, rel.Coverage);
            Assert.DoesNotContain(card.Unmeasured, u => u.Rule == ScoreRuleBook.CiSuccess.Id);
        }
        Assert.Equal(Dim(reads, "reliability").RawScore, Dim(cannot, "reliability").RawScore);
        Assert.Equal(reads.RawOverall, cannot.RawOverall);
        Assert.Equal(reads.Overall, cannot.Overall);
        // A public repository's runs, read the same for anyone, are still scored.
        Assert.Contains(Dim(ScoreRuleBook.Score(Clean with { CiSuccessPct = 40 }), "reliability").Factors, f => f.Rule == ScoreRuleBook.CiSuccess.Id && f.Points == -15);
    }

    [Theory]
    [InlineData(0.4951, "49.5%")]
    [InlineData(0.49999, "49.9%")]
    [InlineData(0.5, "50%")]
    [InlineData(0.8515, "85%")]
    [InlineData(0.9996, "99.9%")]
    [InlineData(1.0, "100%")]
    [InlineData(0.2634, "26%")]
    public void Coverage_is_never_shown_rounded_onto_the_floor_it_is_below(double coverage, string shown) =>
        Assert.Equal(shown, ScoreRuleBook.CoverageText(coverage));

    [Fact]
    public void A_dimension_just_below_the_floor_does_not_say_half_its_points_were_read()
    {
        // Security with a partial scan of 76 of 240 commits: (49 + 137 × 76 ÷ 240) ÷ 186 ≈ 0.4967, below the 50% floor.
        var card = ScoreRuleBook.Score(Clean with { SecretScanPartial = true, CommitsScanned = 76 });
        var sec = Dim(card, "security");

        Assert.True(sec.NotMeasured);
        Assert.True(sec.Coverage is > 0.495 and < 0.5, sec.Coverage.ToString(CultureInfo.InvariantCulture));
        Assert.DoesNotContain("50%", sec.Summary);
        Assert.Contains("49.", sec.Summary);
    }

    [Fact]
    public void A_size_on_a_footprint_band_edge_shows_one_more_decimal()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var card = ScoreRuleBook.Score(Clean with { PackSizeKb = (long)(5.004 * 1024 * 1024), HistoryOnlyBytes = (long)(50.04 * MiB) });
            var foot = Dim(card, "footprint");

            var pack = Assert.Single(foot.Factors, f => f.Rule == ScoreRuleBook.PackSize.Id);
            Assert.Equal(-20, pack.Points);
            Assert.Equal("5.004 GB", pack.Value);
            var blobs = Assert.Single(foot.Factors, f => f.Rule == ScoreRuleBook.HistoryOnlyLargeFiles.Id);
            Assert.Equal(-15, blobs.Points);
            Assert.Equal("50.04 MB", blobs.Value);

            // Away from an edge, a size reads as before.
            var heavy = Dim(ScoreRuleBook.Score(Clean with { PackSizeKb = 6L * 1024 * 1024, HistoryOnlyBytes = (long)(600 * MiB) }), "footprint");
            Assert.Equal("6 GB", heavy.Factors.Single(f => f.Rule == ScoreRuleBook.PackSize.Id).Value);
            Assert.Equal("600 MB", heavy.Factors.Single(f => f.Rule == ScoreRuleBook.HistoryOnlyLargeFiles.Id).Value);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Runs_reported_with_no_ci_configured_do_not_apply()
    {
        var card = ScoreRuleBook.Score(Clean with { CiSystems = [], CiRunsRead = true, CiSuccessPct = 40 });
        var rel = Dim(card, "reliability");

        Assert.Equal(ScoreRuleBook.NotApplicable, rel.Rules.Single(o => o.Rule == ScoreRuleBook.CiSuccess.Id).State);
        Assert.Contains(rel.Factors, f => f.Rule == ScoreRuleBook.ContinuousIntegration.Id && f.Points == -20);
        Assert.Contains(Dim(card, "testing").Factors, f => f.Rule == ScoreRuleBook.TestsInCi.Id && f.Points == -10);
    }

    [Fact]
    public void A_partial_secret_scan_counts_for_the_share_of_history_it_read()
    {
        var card = ScoreRuleBook.Score(Clean with { SecretScanPartial = true, CommitsScanned = 120 });
        var sec = Dim(card, "security");

        // Scanned budgets 60 + 30 + 30 + 12 + 5 = 137 at half; the rest 25 + 10 + 4 + 5 + 5 = 49 in full.
        Assert.Equal(Math.Round((49 + 137 * 0.5) / 186, 4), sec.Coverage);
        Assert.Equal(Math.Round(20 * (49 + 137 * 0.5) / 186, 3), sec.Effective);
        Assert.Equal(100, sec.Score);
        Assert.All(sec.Rules.Where(o => o.Rule is "security.live-credentials" or "security.buried-credentials"), o =>
        {
            Assert.Equal(ScoreRuleBook.Measured, o.State);
            Assert.Contains("120 of 240", o.Reason);
        });
        Assert.Empty(card.Unmeasured);
        Assert.Contains(sec.Factors, f => f.Rule == ScoreRuleBook.NoCredentials.Id && f.Value == "none in the part scanned");
        Assert.Contains("secret scan is partial", card.ConfidenceNote);
    }

    [Fact]
    public void Below_the_floor_a_dimension_is_not_measured_and_its_weight_goes_to_the_others()
    {
        var card = ScoreRuleBook.Score(Clean with { SecretScanPartial = true, CommitsScanned = 0, DaysSinceLastCommit = 100 });
        var sec = Dim(card, "security");

        Assert.Equal(Math.Round(49 / 186.0, 4), sec.Coverage);
        Assert.True(sec.NotMeasured);
        Assert.Equal(0, sec.Effective);
        Assert.Equal(0, sec.Share);
        Assert.Equal(20, sec.Weight);
        Assert.Equal(5, card.Unmeasured.Count(u => u.Rule.StartsWith("security.", StringComparison.Ordinal)));
        Assert.Contains(card.Unmeasured, u => u.Rule == ScoreRuleBook.ConflictsInHistory.Id);
        Assert.DoesNotContain("security", card.Verdict, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, card.Dimensions.Sum(d => d.Share), 3);
        Assert.Equal("low", card.Confidence);
        Assert.Contains("Left out of the overall score, as not measured: security.", card.ConfidenceNote);
        // All of Security's 20 and Reliability's 6 of 101 unmeasured: 1 − Σ effective ÷ 100.
        Assert.Contains($"{ScoreRuleBook.Round(100 - card.Dimensions.Sum(d => d.Effective)):0}% of the points at stake", card.ConfidenceNote);
        // Vitality lost 15 for a last commit 100 days ago, and is the only loss among the dimensions still counted.
        var rest = card.Dimensions.Where(d => d.Effective > 0).ToList();
        Assert.Equal(ScoreRuleBook.Round(rest.Sum(d => d.RawScore * d.Effective) / rest.Sum(d => d.Effective), 2), card.RawOverall);
    }

    [Fact]
    public void Too_little_code_gives_testing_no_weight()
    {
        var card = ScoreRuleBook.Score(Clean with { CodeFiles = 2 });
        var test = Dim(card, "testing");

        Assert.Equal(0, test.Weight);
        Assert.Equal(0, test.Effective);
        Assert.Contains(test.Factors, f => f.Rule == ScoreRuleBook.TooLittleCode.Id);
        Assert.All(test.Rules.Where(o => o.Rule != ScoreRuleBook.TooLittleCode.Id), o => Assert.Equal(ScoreRuleBook.NotApplicable, o.State));
        Assert.Equal(100, card.Overall);
    }

    [Fact]
    public void Footprint_reads_the_pack_and_history_only_blobs_and_spares_github_the_100_mib_band()
    {
        var heavy = ScoreRuleBook.Score(Clean with { PackSizeKb = 6L * 1024 * 1024, HistoryOnlyBytes = (long)(600 * MiB) });
        var foot = Dim(heavy, "footprint");
        Assert.Contains(foot.Factors, f => f.Rule == ScoreRuleBook.PackSize.Id && f.Points == -20);
        Assert.Contains(foot.Factors, f => f.Rule == ScoreRuleBook.HistoryOnlyLargeFiles.Id && f.Points == -30);
        Assert.Equal(1, foot.Coverage);

        // Between 1 and 5 GB the pack size is a note: it takes nothing.
        var middling = Dim(ScoreRuleBook.Score(Clean with { PackSizeKb = 2L * 1024 * 1024 }), "footprint");
        Assert.Contains(middling.Factors, f => f.Rule == ScoreRuleBook.PackSize.Id && f.Points == 0 && f.Tone == "neutral");
        Assert.Equal(100, middling.Score);

        // A file of 120 MiB: off GitHub −25; on GitHub, which refuses the push, it falls to the 50 MiB band.
        var big = Clean with { LargeFilesAtHead = 1, LargestFileAtHead = "data/dump.bin", LargestFileAtHeadBytes = (long)(120 * MiB) };
        Assert.Contains(Dim(ScoreRuleBook.Score(big with { OnGitHub = false }), "footprint").Factors, f => f.Rule == ScoreRuleBook.LargeFilesAtHead.Id && f.Points == -25);
        Assert.Contains(Dim(ScoreRuleBook.Score(big), "footprint").Factors, f => f.Rule == ScoreRuleBook.LargeFilesAtHead.Id && f.Points == -10);
    }

    [Fact]
    public void Whole_percentages_add_up_to_100_by_the_largest_remainder()
    {
        Assert.Equal([34, 33, 33], ScoreRuleBook.WholePercents([1, 1, 1]));
        Assert.Equal([0, 0], ScoreRuleBook.WholePercents([0, 0]));
        Assert.Equal([67, 33], ScoreRuleBook.WholePercents([2, 1]));
        var rnd = new Random(7);
        for (var i = 0; i < 500; i++)
        {
            var shares = Enumerable.Range(0, rnd.Next(1, 9)).Select(_ => rnd.NextDouble() * 20).ToList();
            Assert.Equal(100, ScoreRuleBook.WholePercents(shares).Sum());
        }
    }

    [Fact]
    public void A_figure_near_a_band_edge_shows_one_more_decimal()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal("30.2%", ScoreRuleBook.Show(ScoreRuleBook.OrphanedFiles, 30.2, "{0:0}%"));
            Assert.Equal("29.6%", ScoreRuleBook.Show(ScoreRuleBook.OrphanedFiles, 29.6, "{0:0}%"));
            Assert.Equal("30%", ScoreRuleBook.Show(ScoreRuleBook.OrphanedFiles, 30, "{0:0}%"));
            Assert.Equal("45%", ScoreRuleBook.Show(ScoreRuleBook.OrphanedFiles, 45.3, "{0:0}%"));
            Assert.Equal("6.04%", ScoreRuleBook.Show(ScoreRuleBook.RevertRate, 6.04, "{0:0.#}%"));
            Assert.Equal("none", ScoreRuleBook.Show(ScoreRuleBook.RevertRate, 6.04, "none"));

            var card = ScoreRuleBook.Score(Clean with { OrphanedPct = 30.2 });
            var factor = Assert.Single(Dim(card, "resilience").Factors, f => f.Rule == ScoreRuleBook.OrphanedFiles.Id);
            Assert.Equal("30.2%", factor.Value);
            Assert.Equal("> 30% → −15", factor.Band);
            Assert.Equal(-15, factor.Points);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  The worked example on /method/score
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_worked_example_scores_the_figures_worked_by_hand()
    {
        var card = ScoreRuleBook.Score(ScoreRuleBook.Example);

        // Security: no SECURITY.md −5, no dependency bot −5.
        Assert.Equal(90, Dim(card, "security").Score);
        // Reliability: fixes 40% −8 over 86 of 101 points measured (CI success not reported).
        var rel = Dim(card, "reliability");
        Assert.Equal(0.8515, rel.Coverage);
        Assert.Equal(90.60, rel.RawScore);
        Assert.Equal(91, rel.Score);
        Assert.Equal(12.772, rel.Effective);
        // Maintainability: rework 30% −5. Team resilience: bus factor 2 −18, top contributor 70% −5.
        Assert.Equal(95, Dim(card, "maintainability").Score);
        Assert.Equal(77, Dim(card, "resilience").Score);
        Assert.Equal(100, Dim(card, "vitality").Score);
        // Craft: message score 68 −4, checklist 70% −5. Testing: 22% of code changes with tests −8.
        Assert.Equal(91, Dim(card, "craft").Score);
        Assert.Equal(92, Dim(card, "testing").Score);
        Assert.Equal(100, Dim(card, "footprint").Score);
        // (90×20 + 90.60×12.772 + 95×10 + 77×15 + 100×10 + 91×10 + 92×15 + 100×5) ÷ 97.772 = 90.5386…
        Assert.Equal(90.54, card.RawOverall);
        Assert.Equal(91, card.Overall);
        Assert.Equal("A", card.Grade);
        Assert.False(card.Capped);
        Assert.Equal(46, card.Checks);
        Assert.Equal(45, card.Measured);
        Assert.Equal(ScoreRuleBook.CiSuccess.Id, Assert.Single(card.Unmeasured).Rule);
        Assert.Equal("medium", card.Confidence);
        Assert.Equal([21, 13, 10, 16, 10, 10, 15, 5], ScoreRuleBook.WholePercents(card.Dimensions.Select(d => d.Effective).ToList()));
    }

    // ---------------------------------------------------------------------------------------------------------------
    //  Outcomes, for any inputs
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void For_any_inputs_every_rule_leaves_one_outcome_and_the_points_add_up()
    {
        var rnd = new Random(20261206);
        T Pick<T>(params T[] xs) => xs[rnd.Next(xs.Length)];
        double Pct() => Pick(0, 0.5, 1, 3, 5, 6, 10, 12, 15, 20, 25, 30, 35, 40, 50, 60, 70, 80, 85, 99, 100) + Pick(0, 0, 0.04, 0.4, 0.6);

        for (var i = 0; i < 3000; i++)
        {
            var commits = Pick(0, 5, 29, 30, 49, 50, 149, 150, 199, 200, 5000);
            var x = new ScoreInputs
            {
                OnGitHub = rnd.Next(2) == 0, Commits = commits, HumanCommits = rnd.Next(4) == 0 ? 0 : commits, People = Pick(0, 1, 2, 3, 10, 40),
                CodeFiles = Pick(0, 2, 3, 50), Kloc = Pick(0, 0.4, 12), AgeDays = Pick(10, 730, 731, 4000),
                LiveCredentials = Pick(0, 0, 1, 3), LivePossibleCredentials = Pick(0, 1, 4), BuriedCredentials = Pick(0, 2, 9), BuriedPossibleCredentials = Pick(0, 5),
                CredentialsInTests = Pick(0, 7), SecretScanPartial = rnd.Next(4) == 0, CommitsScanned = Pick(0, commits / 2, commits),
                CredentialFilesAtHead = Pick(0, 1, 4), CredentialFilesInHistory = Pick(0, 5), CredentialFixtures = Pick(0, 2), SignedPct = Pct(),
                HasSecurityPolicy = rnd.Next(2) == 0, HasDependencyBot = rnd.Next(2) == 0, DependencyManifests = Pick(0, 2),
                RevertPct = Pct() / 5, FixPct = Pct(), QuickCorrectionPct = Pct() / 4, ConflictMarkersAtHead = Pick(0, 0, 2), ConflictMarkerCommits = Pick(0, 1, 8),
                CiSystems = Pick<IReadOnlyList<string>>([], ["GitHub Actions"]), CiRunsRead = rnd.Next(2) == 0, CiSuccessPct = Pct(), CiRuns = 20,
                GiantCommitPct = Pct() / 3, MedianCommitLines = Pick(10, 200, 201, 900), DebtPerKloc = Pct() / 3, SuppressionsAtHead = Pick(0, 30, 400),
                ReworkPct = Pct(), LargestFile = Pick<string?>(null, "src/a/b.cs"), LargestFileLines = Pick(0, 3000, 3001, 9000), CrossModulePairs = Pick(0, 5, 10), JunkFiles = Pick(0, 3, 51),
                BusFactor = Pick(0, 1, 2, 3, 4), BusFactorFirst = Pick<string?>(null, "Ada"), TopContributorPct = Pct(), OrphanedPct = Pct(), Active90 = Pick(0, 1, 2, 9),
                OneAndDonePct = Pct(), Newcomers12Months = Pick(0, 3),
                DaysSinceLastCommit = Pick(0, 31, 91, 181, 366, 731), Last6Months = Pick(0, 40), Prev6Months = Pick(0, 9, 10, 80), TrendPct = Pick(-80, -50, 0, 40),
                Tags = Pick(0, 4), DaysSinceLastTag = Pick<int?>(null, 30, 366), UnreleasedCommits = Pick(0, 21), MedianDaysBetweenTags = Pick<double?>(null, 45), Archived = rnd.Next(6) == 0,
                MessageScore = Pick(20, 49, 50, 64, 65, 74, 75, 95), VaguePct = Pct() / 3, ChecklistPct = Pick(20, 39, 40, 59, 60, 79, 80, 100),
                ChecklistMissing = Pick<IReadOnlyList<string>>([], ["Licence", "Security policy"]), PullRequestPct = Pct(), StaleBranches = Pick(0, 21), ConventionalPct = Pct(),
                AiCommits = Pick(0, 4), AiCommitPct = 3,
                TestFiles = Pick(0, 6), TestLinePct = Pct() / 2, CodeCommitsWithTestsPct = Pct(), SkippedTests = Pick(0, 11, 51),
                PackSizeKb = Pick(10L, 2L * 1024 * 1024, 6L * 1024 * 1024), HistoryOnlyBytes = Pick(0L, (long)(60 * MiB), (long)(700 * MiB)),
                LargeFilesAtHead = Pick(0, 1), LargestFileAtHead = "a.bin", LargestFileAtHeadBytes = Pick(0L, (long)(60 * MiB), (long)(120 * MiB)), UsesLfs = rnd.Next(3) == 0,
            };
            var card = ScoreRuleBook.Score(x);
            var where = $"case {i}";

            Assert.Same(x, card.Inputs);
            Assert.Equal(ScoreRuleBook.Dimensions.Select(d => d.Key), card.Dimensions.Select(d => d.Key));
            foreach (var d in card.Dimensions)
            {
                Assert.Equal(ScoreRuleBook.Rules.Where(r => r.Dimension == d.Key).Select(r => r.Id), d.Rules.Select(o => o.Rule));
                Assert.DoesNotContain(d.Rules, o => o.Reason == "not reached by the scorer");
                Assert.All(d.Rules, o =>
                {
                    Assert.Contains(o.State, new[] { ScoreRuleBook.Measured, ScoreRuleBook.NotApplicable, ScoreRuleBook.NotMeasured });
                    Assert.InRange(o.Points, 0, ScoreRuleBook.Find(o.Rule)!.MaxPoints);
                    if (o.State != ScoreRuleBook.Measured) Assert.Equal(0, o.Points);
                });
                // Every factor comes from a rule of its dimension, with the points that rule's outcome took.
                Assert.All(d.Factors, f => Assert.Equal(-f.Points, d.Rules.Single(o => o.Rule == f.Rule).Points));
                var lost = d.Rules.Sum(o => o.Points);
                Assert.Equal(lost, -d.Factors.Sum(f => f.Points));
                // Points lost = (100 − raw score) × coverage; with everything measured, simply 100 − raw score.
                if (d.Coverage == 1) Assert.Equal(lost, 100 - d.RawScore, 2);
                else if (d.Coverage > 0) Assert.True(Math.Abs(lost - (100 - d.RawScore) * d.Coverage) < 0.05, $"{where} {d.Key}: {lost} vs {(100 - d.RawScore) * d.Coverage}");
                Assert.Equal(d.Coverage < ScoreRuleBook.CoverageFloor, d.NotMeasured);
                Assert.Equal((int)ScoreRuleBook.Round(Math.Clamp(d.RawScore, 0, 100)), d.Score);
            }
            Assert.Equal(card.Checks, card.Measured + card.Unmeasured.Count);
            Assert.InRange(card.Overall, 0, 100);
            Assert.Equal(ScoreRuleBook.Grade(card.Overall), card.Grade);
            Assert.Equal(card.Capped ? ScoreRuleBook.LiveCredentialCap : (int)ScoreRuleBook.Round(card.RawOverall), card.Overall);
            if (card.Capped) Assert.True(x.LiveCredentials > 0, where);
            if (card.Dimensions.Any(d => d.Effective > 0))
            {
                Assert.Equal(1, card.Dimensions.Sum(d => d.Share), 3);
                Assert.Equal(100, ScoreRuleBook.WholePercents(card.Dimensions.Select(d => d.Effective).ToList()).Sum());
            }
            Assert.True(card.Actions.Count <= ScoreRuleBook.MaxActions);
            Assert.DoesNotContain(card.Actions, a => a.Title.Contains('{') || a.Why.Contains('{'));
            Assert.Equal(card.Actions.OrderBy(a => a.Priority).Select(a => a.Priority), card.Actions.Select(a => a.Priority));
            // The same inputs always give the same card.
            Assert.Equal(JsonSerializer.Serialize(card, ReportStore.Json), JsonSerializer.Serialize(ScoreRuleBook.Score(x), ReportStore.Json));
        }
    }

    [Fact]
    public void A_report_from_before_the_rule_book_still_reads()
    {
        const string old = """{"overall":72,"grade":"C","verdict":"v","confidence":"high","confidenceNote":"n","dimensions":[{"key":"security","name":"Security","weight":20,"score":80,"grade":"B","summary":"s","factors":[{"label":"Signed commits","value":"0%","points":-4,"tone":"warn"}]}],"actions":[]}""";

        var card = JsonSerializer.Deserialize<ScoreCard>(old, ReportStore.Json)!;

        Assert.Equal(0, card.RuleBook);
        Assert.Null(card.Inputs);
        Assert.Empty(card.Dimensions[0].Rules);
        Assert.Null(card.Dimensions[0].Factors[0].Rule);
        Assert.Equal(72, card.Overall);
    }
}
