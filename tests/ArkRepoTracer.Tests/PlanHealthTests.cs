using ArkRepoTracer.Analysis;

namespace ArkRepoTracer.Tests;

/// <summary>Plan health: a status read from the owner's bill, apart from the ARK score, and silent when the bill was not read.</summary>
public class PlanHealthTests
{
    /// <summary>A Free plan halfway through the month, every allowance read and comfortably inside.</summary>
    private static readonly PlanHealthInputs Comfortable = new()
    {
        PlanKnown = true, PlanName = "Free", MonthGone = 0.5,
        BilledUsd = 0m,
        SharedStorageGb = 0.1, SharedStorageIncludedGb = 0.5, PackagesStorageGb = 0.05,
        ComputeUsd = 4m, ComputeIncludedUsd = 16m,
        LfsStorageGb = 0.2, LfsStorageIncludedGb = 10, LfsBandwidthGb = 1, LfsBandwidthIncludedGb = 10,
        PackagesTransferGb = 0.2, PackagesTransferIncludedGb = 1,
    };

    private static Models.Factor Factor(PlanHealthCard card, PlanRule rule) => Assert.Single(card.Factors, f => f.Rule == rule.Id);

    [Fact]
    public void Without_the_bill_it_says_it_is_not_available_and_nothing_else()
    {
        var card = PlanHealth.Score(new PlanHealthInputs { PrivatePackages = 12, UntaggedVersions = 400 });

        Assert.Null(card.Status);
        Assert.Equal("Plan health: not available without access", card.Verdict);
        Assert.Equal(PlanHealth.NotAvailable, card.Verdict);
        Assert.Empty(card.Factors);
        Assert.Equal(PlanHealthRuleBook.Rules.Where(r => r.IsCheck).Select(r => r.Id), card.Unmeasured.Select(u => u.Rule));
        Assert.All(card.Unmeasured, u => Assert.Equal(ScoreRuleBook.NotMeasuredReason, u.Reason));
    }

    [Fact]
    public void The_reason_given_for_a_missing_bill_is_carried_through()
    {
        var card = PlanHealth.Score(new PlanHealthInputs { Reasons = new Dictionary<string, string> { ["BilledUsd"] = "Plan: Read-only not granted" } });

        Assert.Null(card.Status);
        Assert.All(card.Unmeasured, u => Assert.Equal("Plan: Read-only not granted", u.Reason));
    }

    [Fact]
    public void A_share_just_short_of_a_band_never_reads_as_reaching_it()
    {
        // 0.498 of 0.5 GB is 99.6%: worth watching, not over, and it says 99.6%, not 100%.
        var near = PlanHealth.Score(Comfortable with { SharedStorageGb = 0.498, LfsStorageGb = 7.96 });
        var storage = Factor(near, PlanHealthRuleBook.SharedStorage);
        Assert.Equal("warn", storage.Tone);
        Assert.Contains("(99.6%)", storage.Value);
        Assert.DoesNotContain("(100%)", storage.Value);
        // 7.96 of 10 GB is 79.6%: on track, and it says 79.6%, not 80%.
        var lfs = Factor(near, PlanHealthRuleBook.LfsStorage);
        Assert.Equal("good", lfs.Tone);
        Assert.Contains("(79.6%)", lfs.Value);

        // Away from an edge, and on one, a whole number.
        Assert.Equal("85", PlanHealth.Percent(PlanHealthRuleBook.SharedStorage, 85.2));
        Assert.Equal("100", PlanHealth.Percent(PlanHealthRuleBook.SharedStorage, 100));
        Assert.Equal("99.96", PlanHealth.Percent(PlanHealthRuleBook.SharedStorage, 99.96));
    }

    [Fact]
    public void Everything_inside_its_allowance_is_on_track()
    {
        var card = PlanHealth.Score(Comfortable);

        Assert.Equal("on-track", card.Status);
        Assert.Equal("Plan health: on track on Free.", card.Verdict);
        Assert.Empty(card.Unmeasured);
        Assert.All(card.Factors, f => Assert.Equal(0, f.Points));
        Assert.Equal("good", Factor(card, PlanHealthRuleBook.SharedStorage).Tone);
        // 25% of compute with half the month gone runs behind the month's pace.
        Assert.Equal("good", Factor(card, PlanHealthRuleBook.ComputePace).Tone);
    }

    [Fact]
    public void Storage_past_the_allowance_is_over()
    {
        var card = PlanHealth.Score(Comfortable with { SharedStorageGb = 0.62 });

        Assert.Equal("over", card.Status);
        var factor = Factor(card, PlanHealthRuleBook.SharedStorage);
        Assert.Equal("bad", factor.Tone);
        Assert.Equal("0.62 GB of 0.5 GB (124%)", factor.Value);
        Assert.Equal("Plan health: over on Free. Actions and Packages storage: 0.62 GB of 0.5 GB (124%).", card.Verdict);
    }

    [Fact]
    public void Anything_billed_is_over()
    {
        var card = PlanHealth.Score(Comfortable with { BilledUsd = 3.20m });

        Assert.Equal("over", card.Status);
        Assert.Equal("$3.20 so far", Factor(card, PlanHealthRuleBook.Billed).Value);
    }

    [Fact]
    public void Close_to_an_allowance_is_worth_watching()
    {
        var card = PlanHealth.Score(Comfortable with { LfsStorageGb = 8.5 });

        Assert.Equal("watch", card.Status);
        Assert.Equal("warn", Factor(card, PlanHealthRuleBook.LfsStorage).Tone);
        Assert.StartsWith("Plan health: worth watching on Free. Git LFS storage:", card.Verdict);
    }

    [Fact]
    public void Running_ahead_of_the_month_is_worth_watching()
    {
        // 60% of compute used with only 30% of the month gone: twice the pace.
        var card = PlanHealth.Score(Comfortable with { ComputeUsd = 9.6m, MonthGone = 0.3 });

        Assert.Equal("watch", card.Status);
        Assert.Equal("good", Factor(card, PlanHealthRuleBook.Compute).Tone);
        var pace = Factor(card, PlanHealthRuleBook.ComputePace);
        Assert.Equal("warn", pace.Tone);
        Assert.Equal("60% used with 30% of the month gone", pace.Value);
    }

    [Fact]
    public void Pace_is_not_judged_at_the_very_start_of_the_month_or_once_close()
    {
        var early = PlanHealth.Score(Comfortable with { ComputeUsd = 4m, MonthGone = 0.02 });
        Assert.DoesNotContain(early.Factors, f => f.Rule == PlanHealthRuleBook.ComputePace.Id);
        Assert.Equal("on-track", early.Status);

        var close = PlanHealth.Score(Comfortable with { ComputeUsd = 14m, MonthGone = 0.3 });
        Assert.DoesNotContain(close.Factors, f => f.Rule == PlanHealthRuleBook.ComputePace.Id);
        Assert.Equal("watch", close.Status);
    }

    [Fact]
    public void Compute_past_what_the_plan_includes_is_watch_not_over_because_public_minutes_count_too()
    {
        var card = PlanHealth.Score(Comfortable with { ComputeUsd = 30m });

        Assert.Equal("watch", card.Status);
        Assert.Equal("warn", Factor(card, PlanHealthRuleBook.Compute).Tone);
    }

    [Fact]
    public void Package_inventory_is_evidence_that_never_moves_the_status()
    {
        var card = PlanHealth.Score(Comfortable with { PrivatePackages = 9, PrivatePackageVersions = 1200, UntaggedVersions = 800, VersionsOlderThan90Days = 1000, PrivatePackagesLinkedToPublicRepos = 4 });

        Assert.Equal("on-track", card.Status);
        foreach (var rule in new[] { PlanHealthRuleBook.PrivatePackages, PlanHealthRuleBook.UntaggedVersions, PlanHealthRuleBook.OldVersions, PlanHealthRuleBook.PrivateLinkedToPublic })
        {
            Assert.False(rule.IsCheck);
            Assert.Equal("neutral", Factor(card, rule).Tone);
        }
        Assert.Equal("9 with 1,200 versions", Factor(card, PlanHealthRuleBook.PrivatePackages).Value);
    }

    [Fact]
    public void An_allowance_with_no_known_plan_is_not_measured_for_want_of_the_plan()
    {
        var card = PlanHealth.Score(new PlanHealthInputs { PlanKnown = false, BilledUsd = 0m, SharedStorageGb = 0.3, MonthGone = 0.5 });

        Assert.Equal("on-track", card.Status);
        var storage = Assert.Single(card.Unmeasured, u => u.Rule == PlanHealthRuleBook.SharedStorage.Id);
        Assert.Equal("the plan is not known", storage.Reason);
        Assert.Equal(ScoreRuleBook.NotMeasuredReason, Assert.Single(card.Unmeasured, u => u.Rule == PlanHealthRuleBook.LfsStorage.Id).Reason);
    }

    [Fact]
    public void Plan_health_is_a_status_with_no_grade_or_number()
    {
        Assert.Null(typeof(PlanHealthCard).GetProperty("Grade"));
        Assert.Null(typeof(PlanHealthCard).GetProperty("Score"));
        Assert.Null(typeof(PlanHealthCard).GetProperty("Overall"));
        var ids = PlanHealthRuleBook.Rules.Select(r => r.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(PlanHealthRuleBook.Rules, r => Assert.All(r.Bands, b => Assert.Contains(b.Status, new[] { "on-track", "watch", "over", "note" })));
        Assert.All(PlanHealthRuleBook.Rules.Where(r => !r.IsCheck), r => Assert.All(r.Bands, b => Assert.Equal("note", b.Status)));
    }

    [Fact]
    public void Every_band_reads_in_plain_words_never_as_otherwise()
    {
        Assert.All(PlanHealthRuleBook.Rules, r => Assert.All(r.Bands, b => Assert.DoesNotContain("otherwise", b.Describe(r.Unit))));
        var card = PlanHealth.Score(Comfortable);
        Assert.Equal("under 80% of the included amount", Factor(card, PlanHealthRuleBook.SharedStorage).Band);
        Assert.Equal("nothing billed", Factor(card, PlanHealthRuleBook.Billed).Band);
        Assert.Equal("keeping to the month's pace", Factor(card, PlanHealthRuleBook.ComputePace).Band);
    }
}
