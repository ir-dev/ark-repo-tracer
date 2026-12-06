using System.Globalization;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

/// <summary>
/// What the live plan and usage look read about the owner's account, for Plan health. Null means not measured;
/// <see cref="Reasons"/> says why. Nothing here is ever stored.
/// </summary>
public sealed record PlanHealthInputs
{
    public bool PlanKnown { get; init; }
    public string? PlanName { get; init; }
    /// <summary>The share of the billing month that has passed, 0 to 1.</summary>
    public double MonthGone { get; init; }
    /// <summary>Actions and Packages storage, the average stored so far this month.</summary>
    public double? SharedStorageGb { get; init; }
    public double? SharedStorageIncludedGb { get; init; }
    /// <summary>The Packages part of the shared storage.</summary>
    public double? PackagesStorageGb { get; init; }
    public decimal? ComputeUsd { get; init; }
    public decimal? ComputeIncludedUsd { get; init; }
    /// <summary>Net billed so far this month.</summary>
    public decimal? BilledUsd { get; init; }
    public double? LfsStorageGb { get; init; }
    public double? LfsStorageIncludedGb { get; init; }
    public double? LfsBandwidthGb { get; init; }
    public double? LfsBandwidthIncludedGb { get; init; }
    public double? PackagesTransferGb { get; init; }
    public double? PackagesTransferIncludedGb { get; init; }
    public int? PrivatePackages { get; init; }
    public int? PrivatePackageVersions { get; init; }
    /// <summary>Container versions with no tag, among those read.</summary>
    public int? UntaggedVersions { get; init; }
    /// <summary>Private package versions older than 90 days, among those read.</summary>
    public int? VersionsOlderThan90Days { get; init; }
    /// <summary>Private packages linked to a public repository: they could be made public, and so free.</summary>
    public int? PrivatePackagesLinkedToPublicRepos { get; init; }
    /// <summary>Why an input is null, by property name ("needs access", "Plan: Read-only not granted", …).</summary>
    public IReadOnlyDictionary<string, string> Reasons { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether any line of the bill was read. Without one, Plan health says nothing at all.</summary>
    public bool BillRead => BilledUsd is not null || SharedStorageGb is not null || PackagesStorageGb is not null || ComputeUsd is not null ||
                            LfsStorageGb is not null || LfsBandwidthGb is not null || PackagesTransferGb is not null;
}

/// <summary>
/// Plan health: where the owner's account stands against its plan this month. A status, not a grade: no letter, no
/// number, nothing a badge could show. Live only; never stored.
/// </summary>
public sealed class PlanHealthCard
{
    /// <summary>on-track | watch | over; null when the bill was not read.</summary>
    public string? Status { get; set; }
    public string Verdict { get; set; } = "";
    /// <summary>What each rule found. Points are always 0: Plan health takes no points; the tone says how it stands.</summary>
    public List<Factor> Factors { get; set; } = [];
    public List<UnmeasuredCheck> Unmeasured { get; set; } = [];
    public int RuleBook { get; set; }
}

/// <summary>One band of a Plan health rule.</summary>
/// <param name="Status">on-track | watch | over for a check; note for evidence that never moves the status.</param>
public sealed record PlanBand(BandTest Test, double At, string Status, string? When = null)
{
    public bool Matches(double value) => new Band(Test, At, 0).Matches(value);
    public string Describe(string unit) => When ?? new Band(Test, At, 0).Describe(unit);
    public string Tone => Status switch { "over" => "bad", "watch" => "warn", "on-track" => "good", _ => "neutral" };
}

/// <summary>One rule of Plan health. A different type from <see cref="ScoreRule"/>, so the ARK scorer cannot take one by mistake.</summary>
/// <param name="IsCheck">A check moves the status; a note is evidence and a resolution hint, and never does.</param>
/// <param name="Problem">The usage lexicon's problem for this meter: where a page finds what to do when the rule says
/// over or worth watching. Only an id: Plan health itself never reads the lexicon.</param>
public sealed record PlanRule(string Id, string Label, string Measures, string Applies, string Unit, IReadOnlyList<PlanBand> Bands, bool IsCheck = true, string? Problem = null)
{
    public PlanBand? Pick(double value) => Bands.FirstOrDefault(b => b.Matches(value));
}

/// <summary>
/// The rules of Plan health. Not part of the ARK score: they read the owner's bill, which a public score must neither
/// move with nor reveal. Kept apart from <see cref="ScoreRuleBook"/>, which has no way to reach them.
/// </summary>
public static class PlanHealthRuleBook
{
    /// <summary>At or past this share of an allowance: over. At or past the second: close, worth watching.</summary>
    public const double OverFrom = 1.0, CloseFrom = 0.8;
    /// <summary>An allowance used up over the month running ahead of the month's pace by more than this share is worth watching.</summary>
    public const double PaceMargin = 0.05;
    /// <summary>Pace is judged only once more than this share of the month has gone and more than this share is used.</summary>
    public const double PaceFromMonthGone = 0.03, PaceFromUsed = 0.10;
    /// <summary>Package versions older than this many days, still kept, are evidence of no retention.</summary>
    public const int OldVersionDays = 90;

    public const string Note = "Not part of the ARK score. Shown only to the visitor who lent access, only when the bill could be read, and never stored. A status, not a grade: on track, worth watching, or over.";

    private static PlanBand[] Level() =>
    [
        new(BandTest.AtLeast, OverFrom * 100, "over", "100% of the included amount or more"),
        new(BandTest.AtLeast, CloseFrom * 100, "watch", "80% or more"),
        new(BandTest.Otherwise, 0, "on-track", "under 80% of the included amount"),
    ];

    private static PlanRule Pace(string id, string label, string what, string problem) => new(id, label + ": pace",
        $"{what} used so far against the share of the month gone. Ahead of the month's pace by more than {PaceMargin:0%} means it runs out before the month ends.",
        $"only when more than {PaceFromUsed:0%} and under {CloseFrom:0%} is used, and more than {PaceFromMonthGone:0%} of the month has gone", "× the pace",
        [new(BandTest.Above, 1 + PaceMargin, "watch", $"ahead of the month's pace by more than {PaceMargin:0%}"), new(BandTest.Otherwise, 0, "on-track", "keeping to the month's pace")], Problem: problem);

    private const string WhenPlanKnown = "only when the plan, and so what it includes, is known";

    public static readonly PlanRule Billed = new("plan.billed", "Billed this month",
        "The net amount GitHub has billed so far this month, after what the plan includes.", "always", " USD",
        [new(BandTest.Above, 0, "over", "anything billed"), new(BandTest.Otherwise, 0, "on-track", "nothing billed")], Problem: "billing.overage");

    public static readonly PlanRule SharedStorage = new("plan.shared-storage", "Actions and Packages storage",
        "Storage shared by Actions artifacts and GitHub Packages, as the average stored so far this month, against what the plan includes.", WhenPlanKnown, "%", Level(),
        Problem: "storage.shared.over-plan");

    public static readonly PlanRule PackagesStorage = new("plan.packages-storage", "Packages storage",
        "The Packages part of the shared storage, against what the plan includes for Actions and Packages together. Packages alone at or past the allowance leave artifacts no room.", WhenPlanKnown, "%", Level(),
        Problem: "storage.shared.over-plan");

    public static readonly PlanRule Compute = new("plan.compute", "Actions compute",
        "Actions minutes on GitHub-hosted runners this month, priced per runner, against the amount the plan includes. GitHub counts free public-repository minutes in the same total, so past it means worth watching, not over: the bill rule says whether anything was charged.",
        WhenPlanKnown, "%",
        [new(BandTest.AtLeast, OverFrom * 100, "watch", "100% or more (nothing billed by this alone)"), new(BandTest.AtLeast, CloseFrom * 100, "watch", "80% or more"), new(BandTest.Otherwise, 0, "on-track", "under 80% of the included amount")],
        Problem: "actions.compute.ahead-of-pace");

    public static readonly PlanRule ComputePace = Pace("plan.compute-pace", "Actions compute", "Actions compute", "actions.compute.ahead-of-pace");

    public static readonly PlanRule LfsStorage = new("plan.lfs-storage", "Git LFS storage",
        "Git LFS storage, as the average stored so far this month, against what the plan includes.", WhenPlanKnown, "%", Level(),
        Problem: "lfs.storage.over-plan");

    public static readonly PlanRule LfsBandwidth = new("plan.lfs-bandwidth", "Git LFS bandwidth",
        "Git LFS downloads this month against what the plan includes.", WhenPlanKnown, "%", Level(), Problem: "lfs.storage.over-plan");

    public static readonly PlanRule LfsBandwidthPace = Pace("plan.lfs-bandwidth-pace", "Git LFS bandwidth", "Git LFS bandwidth", "lfs.storage.over-plan");

    public static readonly PlanRule PackagesTransfer = new("plan.packages-transfer", "Packages data transfer",
        "Downloads of private packages this month against what the plan includes. Public packages are free.", WhenPlanKnown, "%", Level(),
        Problem: "packages.transfer.over-plan");

    public static readonly PlanRule PackagesTransferPace = Pace("plan.packages-transfer-pace", "Packages data transfer", "Packages data transfer", "packages.transfer.over-plan");

    // Evidence and resolution hints: shown beside the status, never moving it.

    public static readonly PlanRule PrivatePackages = new("plan.private-packages", "Private packages",
        "Private packages and their versions.", "only when packages could be read", "", [new(BandTest.Otherwise, 0, "note", "shown as found")], IsCheck: false);

    public static readonly PlanRule UntaggedVersions = new("plan.untagged-versions", "Untagged container versions",
        "Versions of private container images that carry no tag, among the versions read. Every push of a multi-platform image leaves some; many is evidence that nothing cleans them up.",
        "only when packages could be read", "", [new(BandTest.Otherwise, 0, "note", "shown as found")], IsCheck: false);

    public static readonly PlanRule OldVersions = new("plan.old-versions", $"Package versions older than {OldVersionDays} days",
        $"Private package versions older than {OldVersionDays} days, among the versions read. Kept in large numbers, they are evidence of no retention policy.",
        "only when packages could be read", "", [new(BandTest.Otherwise, 0, "note", "shown as found")], IsCheck: false);

    public static readonly PlanRule PrivateLinkedToPublic = new("plan.private-linked-to-public", "Private packages of public repositories",
        "Private packages linked to a public repository. Made public, they would be free to store and to download: a cheap fix.",
        "only when packages could be read", "", [new(BandTest.Otherwise, 0, "note", "shown as found")], IsCheck: false);

    public static readonly IReadOnlyList<PlanRule> Rules =
    [
        Billed, SharedStorage, PackagesStorage, Compute, ComputePace, LfsStorage, LfsBandwidth, LfsBandwidthPace,
        PackagesTransfer, PackagesTransferPace, PrivatePackages, UntaggedVersions, OldVersions, PrivateLinkedToPublic,
    ];

    public static object Document() => new
    {
        Note,
        Statuses = new[] { "on-track", "watch", "over" },
        Rules = Rules.Select(r => new { r.Id, r.Label, r.Measures, r.Applies, r.Unit, r.IsCheck, LexiconProblem = r.Problem, Bands = r.Bands.Select(b => new { b.Test, b.At, b.Status, Reads = b.Describe(r.Unit) }) }).ToList(),
    };
}

/// <summary>
/// Works out Plan health from <see cref="PlanHealthRuleBook"/>. It is never blended into the ARK score. With no line of
/// the bill read it says so and nothing else: nothing is guessed from the repository's own meters.
/// </summary>
public static class PlanHealth
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public const string NotAvailable = "Plan health: " + ScoreRuleBook.NotMeasuredReason;

    public static PlanHealthCard Score(PlanHealthInputs x)
    {
        var card = new PlanHealthCard { RuleBook = ScoreRuleBook.Version };
        var books = PlanHealthRuleBook.Rules;
        if (!x.BillRead)
        {
            foreach (var rule in books.Where(r => r.IsCheck))
                card.Unmeasured.Add(new UnmeasuredCheck(rule.Id, rule.Label, Why(x, nameof(x.BilledUsd))));
            card.Verdict = NotAvailable;
            return card;
        }

        var statuses = new List<string>();
        void Rate(PlanRule rule, double value, string text)
        {
            if (rule.Pick(value) is not { } band) return;
            card.Factors.Add(new Factor(rule.Label, text, 0, band.Tone, rule.Id, band.Describe(rule.Unit)));
            if (rule.IsCheck) statuses.Add(band.Status);
        }
        void Unmeasured(PlanRule rule, string property) => card.Unmeasured.Add(new UnmeasuredCheck(rule.Id, rule.Label, Why(x, property)));

        // An allowance: how much of it is used, and, for one used up over the month, whether it runs ahead of the month.
        void Allowance(PlanRule rule, PlanRule? pace, double? used, string usedName, double? included, string includedName, Func<double, string> show)
        {
            if (used is not { } u) { Unmeasured(rule, usedName); if (pace is not null) Unmeasured(pace, usedName); return; }
            if (included is not > 0) { Unmeasured(rule, includedName); if (pace is not null) Unmeasured(pace, includedName); return; }
            var f = u / included.Value;
            Rate(rule, 100 * f, $"{show(u)} of {show(included.Value)} ({Percent(rule, 100 * f)}%)");
            if (pace is null || f <= PlanHealthRuleBook.PaceFromUsed || f >= PlanHealthRuleBook.CloseFrom || x.MonthGone <= PlanHealthRuleBook.PaceFromMonthGone) return;
            Rate(pace, f / x.MonthGone, $"{(f * 100).ToString("0", Inv)}% used with {(x.MonthGone * 100).ToString("0", Inv)}% of the month gone");
        }

        // Anything billed is over, whatever it was for.
        if (x.BilledUsd is { } billed) Rate(PlanHealthRuleBook.Billed, (double)billed, Money(billed) + " so far");
        else Unmeasured(PlanHealthRuleBook.Billed, nameof(x.BilledUsd));

        Allowance(PlanHealthRuleBook.SharedStorage, null, x.SharedStorageGb, nameof(x.SharedStorageGb), x.SharedStorageIncludedGb, nameof(x.SharedStorageIncludedGb), Gb);
        Allowance(PlanHealthRuleBook.PackagesStorage, null, x.PackagesStorageGb, nameof(x.PackagesStorageGb), x.SharedStorageIncludedGb, nameof(x.SharedStorageIncludedGb), Gb);
        Allowance(PlanHealthRuleBook.Compute, PlanHealthRuleBook.ComputePace, (double?)x.ComputeUsd, nameof(x.ComputeUsd),
            (double?)x.ComputeIncludedUsd, nameof(x.ComputeIncludedUsd), v => Money((decimal)v));
        Allowance(PlanHealthRuleBook.LfsStorage, null, x.LfsStorageGb, nameof(x.LfsStorageGb), x.LfsStorageIncludedGb, nameof(x.LfsStorageIncludedGb), Gb);
        Allowance(PlanHealthRuleBook.LfsBandwidth, PlanHealthRuleBook.LfsBandwidthPace, x.LfsBandwidthGb, nameof(x.LfsBandwidthGb),
            x.LfsBandwidthIncludedGb, nameof(x.LfsBandwidthIncludedGb), Gb);
        Allowance(PlanHealthRuleBook.PackagesTransfer, PlanHealthRuleBook.PackagesTransferPace, x.PackagesTransferGb, nameof(x.PackagesTransferGb),
            x.PackagesTransferIncludedGb, nameof(x.PackagesTransferIncludedGb), Gb);

        // Evidence and resolution hints from the package inventory: shown, never moving the status.
        if (x.PrivatePackages is { } packages)
            Rate(PlanHealthRuleBook.PrivatePackages, packages, packages.ToString("N0", Inv) + (x.PrivatePackageVersions is { } versions ? $" with {versions.ToString("N0", Inv)} versions" : ""));
        if (x.UntaggedVersions is { } untagged) Rate(PlanHealthRuleBook.UntaggedVersions, untagged, untagged.ToString("N0", Inv));
        if (x.VersionsOlderThan90Days is { } old) Rate(PlanHealthRuleBook.OldVersions, old, old.ToString("N0", Inv));
        if (x.PrivatePackagesLinkedToPublicRepos is { } linked) Rate(PlanHealthRuleBook.PrivateLinkedToPublic, linked, linked.ToString("N0", Inv));

        card.Status = statuses.Contains("over") ? "over" : statuses.Contains("watch") ? "watch" : "on-track";
        var on = x.PlanName is { Length: > 0 } name ? $" on {name}" : "";
        var worst = card.Factors.FirstOrDefault(f => f.Tone == (card.Status == "over" ? "bad" : "warn"));
        card.Verdict = card.Status switch
        {
            "over" => $"Plan health: over{on}. {worst!.Label}: {worst.Value}.",
            "watch" => $"Plan health: worth watching{on}. {worst!.Label}: {worst.Value}.",
            _ => $"Plan health: on track{on}.",
        };
        return card;
    }

    /// <summary>
    /// A share of an allowance, in percent, as a whole number, except where that would round onto or past a band edge the
    /// value has not reached: 99.6% of the included amount reads "99.6", never "100" beside a band of 100% or more.
    /// </summary>
    internal static string Percent(PlanRule rule, double pct)
    {
        bool OnEdge(double shown) => rule.Bands.Any(b => b.Test != BandTest.Otherwise && pct != b.At && (shown == b.At || Math.Sign(shown - b.At) != Math.Sign(pct - b.At)));
        for (var dp = 0; dp < 3; dp++)
        {
            var shown = Math.Round(pct, dp, MidpointRounding.AwayFromZero);
            if (!OnEdge(shown)) return shown.ToString(dp == 0 ? "0" : "0." + new string('0', dp), Inv);
        }
        return pct.ToString("0.000", Inv);
    }

    /// <summary>Why an input was not measured: the reason given for it, or for want of a plan, or for want of access.</summary>
    private static string Why(PlanHealthInputs x, string property) =>
        x.Reasons.TryGetValue(property, out var reason) ? reason
        : property.Contains("Included", StringComparison.Ordinal) && !x.PlanKnown ? "the plan is not known"
        : ScoreRuleBook.NotMeasuredReason;

    private static string Money(decimal usd) => "$" + usd.ToString("0.00", Inv);
    private static string Gb(double gb) => gb.ToString("0.##", Inv) + " GB";
}
