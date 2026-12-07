using System.Globalization;
using ArkRepoTracer.Analysis;

namespace ArkRepoTracer.Services;

/// <summary>One step of a recommendation, as it applies to a look.</summary>
/// <param name="Anchor">Where the look's page lists the step's resolution with its commands filled in (a finding's
/// <c>f{i}-r{j}</c>), or null when no finding lists it; a page then links to the lexicon's own copy.</param>
public sealed record PlanAdviceStep(LexiconStep Step, LexiconResolution Resolution, string? Anchor);

/// <summary>
/// What to do about one meter that Plan health finds over, or worth watching: the lexicon's recommendation for it, the
/// steps that apply to this look, and what the look shows, in plain words.
/// </summary>
/// <param name="Rule">The Plan health rule it answers.</param>
/// <param name="Tone">bad (over) or warn (worth watching), as the rule's band says.</param>
/// <param name="Facts">What this look shows: which half of the meter holds the storage, which repositories hold it,
/// whether this month already counts more than the plan includes, and when the count starts again.</param>
public sealed record PlanAdvice(LexiconRecommendation Entry, string Rule, string Tone, IReadOnlyList<string> Facts,
    IReadOnlyList<PlanAdviceStep> Steps, IReadOnlyList<LexiconSource> Sources)
{
    /// <summary>The look's values for the recommendation's variables, with the lexicon's wording for those it does not know.</summary>
    public AdviceText Text { get; init; } = AdviceText.None;

    /// <summary>The words shown: the title, why and expect, and the do and how of each step that applies.</summary>
    public IEnumerable<string> Words => new[] { Entry.Title, Entry.Why, Entry.Expect }.Concat(Steps.SelectMany(s => new[] { s.Step.Do, s.Step.How }));

    /// <summary>The variables those words use, and which of them this look filled in.</summary>
    public (IReadOnlyList<string> Used, IReadOnlyList<string> Filled) Personal
    {
        get
        {
            var used = AdviceText.Used(Words);
            return (used, used.Where(Text.Values.ContainsKey).ToList());
        }
    }
}

/// <summary>Plan health as a page shows it: the card, and what to do about what it finds.</summary>
/// <param name="FindingsPage">The look's own page, where each step's resolution is listed with its commands: empty on
/// that page itself.</param>
public sealed record PlanHealthView(PlanHealthCard Card, IReadOnlyList<PlanAdvice> Advice, string FindingsPage = "")
{
    /// <summary>The card with the findings' recommendations; none without findings.</summary>
    public static PlanHealthView Of(PlanHealthCard card, UsageFindings? findings, string findingsPage = "") =>
        new(card, findings?.Advice ?? [], findingsPage);
}

/// <summary>
/// Picks the lexicon's recommendations for the meters Plan health finds over or worth watching, and tells, from the
/// look alone, which of their steps apply. The storage meter is shared: when one half holds three quarters of it or
/// more, only that half's recommendation is given; otherwise both, the larger first, and a step already given is not
/// given again. Like the findings, it is built for the browser that asked and never stored.
/// </summary>
public static class UsageRecommendations
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>One half of the shared storage holding this share or more is the half to work on (the lexicon's shared-split, at "warn").</summary>
    public const double OneHalfFrom = 0.75;

    /// <summary>The recommendations for a look, in the order of Plan health's rules. Empty when the bill was not read.</summary>
    /// <param name="findings">The look's findings, in the order the page lists them: where each step's resolution is found.</param>
    public static IReadOnlyList<PlanAdvice> For(UsageReading reading, IReadOnlyList<Finding> findings, UsageLexicon lexicon)
    {
        if (!lexicon.IsValid) return [];
        var card = reading.Health;
        if (card.Status is null) return [];
        var x = reading.HealthInputsWithPackages();
        var text = new AdviceText(UsageVariables.For(reading), lexicon.Variables);
        var given = new List<PlanAdvice>();
        var entriesGiven = new HashSet<string>(StringComparer.Ordinal);
        var stepsGiven = new HashSet<string>(StringComparer.Ordinal);
        // The meters told about so far: the two storage rules read one meter, so what is said of it is said once.
        var metersTold = new HashSet<string>(StringComparer.Ordinal);

        foreach (var factor in card.Factors.Where(f => f.Tone is "bad" or "warn"))
        {
            var rule = PlanHealthRuleBook.Rules.FirstOrDefault(r => r.Id == factor.Rule);
            if (rule?.Problem is not { } problem) continue;
            var entries = lexicon.RecommendationsFor(problem);
            if (entries.Count == 0) continue;
            var halves = Halves(rule, x);
            for (var h = 0; h < halves.Count; h++)
            {
                var entry = entries.FirstOrDefault(e => e.For == halves[h]) ?? entries.FirstOrDefault(e => e.For == "any");
                if (entry is null || !entriesGiven.Add(entry.Id)) continue;
                var steps = entry.Steps
                    .Where(s => Applies(s.When, rule, x, reading) && lexicon.Resolutions.ContainsKey(s.Resolution) && stepsGiven.Add(s.Resolution))
                    .Select(s => new PlanAdviceStep(s, lexicon.Resolutions[s.Resolution], Anchor(findings, s.Resolution)))
                    .ToList();
                if (steps.Count == 0) continue;
                var first = metersTold.Add(IsStorage(rule) ? "storage" : rule.Id);
                given.Add(new PlanAdvice(entry, rule.Id, factor.Tone, Facts(rule, halves[h], first, halves.Count > 1, reading, x), steps,
                    entry.Sources.Where(lexicon.Sources.ContainsKey).Select(id => lexicon.Sources[id]).ToList()) { Text = text });
            }
        }
        return given;
    }

    private static bool IsStorage(PlanRule rule) => rule.Id == PlanHealthRuleBook.SharedStorage.Id || rule.Id == PlanHealthRuleBook.PackagesStorage.Id;

    /// <summary>Actions artifacts and Packages on the shared meter, as averages so far this month, in GB; null when the bill did not split them.</summary>
    private static (double Artifacts, double Packages, double Total)? Split(PlanHealthInputs x) =>
        x is { SharedStorageGb: { } total and > 0, PackagesStorageGb: { } packages }
            ? (Math.Max(0, total - packages), Math.Min(packages, total), total)
            : null;

    /// <summary>Which recommendations of the rule's problem to give, by which half of the shared meter holds the storage.</summary>
    private static IReadOnlyList<string> Halves(PlanRule rule, PlanHealthInputs x)
    {
        if (rule.Id == PlanHealthRuleBook.PackagesStorage.Id) return ["packages"];
        if (rule.Id != PlanHealthRuleBook.SharedStorage.Id) return ["any"];
        if (Split(x) is not { } s) return ["artifacts", "packages"];
        var (larger, smaller, share) = s.Artifacts >= s.Packages ? ("artifacts", "packages", s.Artifacts / s.Total) : ("packages", "artifacts", s.Packages / s.Total);
        return share >= OneHalfFrom ? [larger] : [larger, smaller];
    }

    /// <summary>
    /// Whether a step applies to this look (see <see cref="UsageLexicon.StepWhen"/>). A retention step is left out only
    /// where the look read the retention short already; where it could not tell, the step stays.
    /// </summary>
    private static bool Applies(string when, PlanRule rule, PlanHealthInputs x, UsageReading reading) => when switch
    {
        "always" => true,
        "month-over" => MonthOver(rule, x),
        "public-repo-packages" => x.PrivatePackagesLinkedToPublicRepos > 0,
        "retention-setting-long" => reading.Targets.TopArtifactRepoRead?.Retention is not { Days: <= UsageLexicon.RetentionShortDays },
        "retention-in-force-long" => reading.Targets.TopArtifactRepoRead?.Artifacts.RetentionDays is not <= UsageLexicon.RetentionShortDays,
        _ => false,
    };

    /// <summary>
    /// Whether this month already counts more storage than the plan includes for the whole month: the average so far,
    /// over the share of the month gone, past the allowance. Told for the shared storage meter, the only one with a
    /// recommendation that asks; for any other it is false.
    /// </summary>
    private static bool MonthOver(PlanRule rule, PlanHealthInputs x) =>
        IsStorage(rule) && x.SharedStorageGb is { } average && x.SharedStorageIncludedGb is { } included && included > 0 && average * x.MonthGone > included;

    /// <summary>Where the look's page lists a resolution: the first finding, in the page's order, that lists it.</summary>
    private static string? Anchor(IReadOnlyList<Finding> findings, string resolution)
    {
        for (var i = 0; i < findings.Count; i++)
        {
            var j = findings[i].Resolutions.Select(r => r.Resolution.Id).ToList().IndexOf(resolution);
            if (j >= 0) return $"f{i + 1}-r{j + 1}";
        }
        return null;
    }

    // ---------- what the look shows, in plain words ----------

    /// <param name="first">The first recommendation for this rule: it carries the facts about the whole meter.</param>
    /// <param name="both">Both halves get a recommendation.</param>
    private static IReadOnlyList<string> Facts(PlanRule rule, string half, bool first, bool both, UsageReading reading, PlanHealthInputs x)
    {
        var facts = new List<string>();
        var reset = $"The count starts again on {reading.MonthEnd.UtcDateTime.ToString("d MMMM", Inv)}, in {Fmt.Count(reading.DaysLeft, "day")}.";
        if (!IsStorage(rule))
        {
            if (first) facts.Add(reset);
            return facts;
        }

        if (first && Split(x) is { } s) facts.Add(SplitText(s, both));
        if (Where(reading, half) is { } where) facts.Add(where);
        if (!first) return facts;

        if (x.SharedStorageGb is { } average && x.SharedStorageIncludedGb is { } included && included > 0)
        {
            if (MonthOver(rule, x))
            {
                facts.Add($"The plan includes {Gb(included)} kept for the whole month. Holding {Gb(average)} on average for the {Span(reading.HoursGone)} so far " +
                          $"has already used that up, so this month stays over whatever is deleted now. {reset}");
                // With nothing billed for storage, GitHub holds the account at the limit instead of charging for more.
                var billed = (reading.Snapshot.Billing?.ByRepository ?? []).Where(r => r.Meter is "actions-storage" or "packages-storage").Sum(r => r.Net);
                if (billed <= 0)
                    facts.Add("Nothing is billed for it, so GitHub is most likely blocking instead: with no payment method, or a budget set to stop usage, " +
                              "new artifact uploads and package publishes fail at the limit ('Artifact storage quota has been hit').");
            }
            else if (average > included)
            {
                var runsOut = reading.Snapshot.At + TimeSpan.FromHours(included * reading.HoursInMonth / average - reading.HoursGone);
                facts.Add($"The plan includes {Gb(included)} kept for the whole month. At {Gb(average)} that is used up around {runsOut.UtcDateTime.ToString("d MMMM", Inv)}: " +
                          $"clean up before then and this month can still end inside it. {reset}");
            }
            else
            {
                facts.Add($"At {Gb(average)} it stays inside the {Gb(included)} the plan includes this month, with little room to spare. {reset}");
            }
        }
        else facts.Add(reset);
        return facts;
    }

    private static string SplitText((double Artifacts, double Packages, double Total) s, bool both)
    {
        const double None = 0.005;   // shows as 0 GB
        var artifactsFirst = s.Artifacts >= s.Packages;
        var text = artifactsFirst
            ? s.Packages < None
                ? $"All {Gb(s.Total)} of the Actions and Packages storage is Actions artifacts: private packages take none of it."
                : $"Actions artifacts hold {Gb(s.Artifacts)} of the {Gb(s.Total)} ({Pct(s.Artifacts / s.Total)}), private packages the other {Gb(s.Packages)}."
            : s.Artifacts < None
                ? $"All {Gb(s.Total)} of the Actions and Packages storage is private packages: Actions artifacts take none of it."
                : $"Private packages hold {Gb(s.Packages)} of the {Gb(s.Total)} ({Pct(s.Packages / s.Total)}), Actions artifacts the other {Gb(s.Artifacts)}.";
        return both ? text + " Both halves need work, the larger first." : text;
    }

    /// <summary>Which repositories hold one half of the shared storage, from the bill: where to start. Null without the bill's repository lines.</summary>
    private static string? Where(UsageReading reading, string half)
    {
        var packages = half == "packages";
        var rows = reading.StorageByRepository
            .Select(r => (r.Repository, r.IsThis, Gb: packages ? r.PackagesGb : r.ActionsGb))
            .Where(r => r.Gb > 0).OrderByDescending(r => r.Gb).ToList();
        if (rows.Count == 0) return null;
        var what = packages ? "package storage" : "artifact storage";
        string Name((string? Repository, bool IsThis, double Gb) r) =>
            r.Repository is null ? "packages linked to no repository" : r.Repository + (r.IsThis ? " (this repository)" : "");
        if (rows.Count == 1) return $"All of the {what} is in {Name(rows[0])}.";
        var sum = rows.Sum(r => r.Gb);
        var top = rows[0];
        var next = rows[1];
        return $"Start with {Name(top)}: {(top.Repository is null ? "they hold" : "it holds")} {Pct(top.Gb / sum)} of the {what}, " +
               $"then {Name(next)} ({Pct(next.Gb / sum)}){(rows.Count > 2 ? $" and {(rows.Count - 2).ToString(Inv)} more" : "")}.";
    }

    private static string Gb(double gb) => gb.ToString("0.##", Inv) + " GB";
    private static string Pct(double f) => (f * 100).ToString("0", Inv) + "%";
    private static string Span(double hours) => hours < 48 ? Fmt.Count((long)Math.Round(hours), "hour") : (hours / 24).ToString("0.#", Inv) + " days";
}
