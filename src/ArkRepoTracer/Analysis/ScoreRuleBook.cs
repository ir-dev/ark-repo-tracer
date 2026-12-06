using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Analysis;

// =====================================================================================================================
//  THE ARK SCORE: HOW IT IS DECIDED
//
//  This one file holds every rule, threshold and number behind the ARK score, and the function that applies them.
//  /method/score renders it as it stands and /method/score.json gives it as data, so the page and the score can never
//  disagree.
//
//    Part 1. The rule book: principles, grades, the coverage rule, dimensions, and one record per rule.
//    Part 2. The rules, applied: Score(ScoreInputs) → ScoreCard. Pure: the same inputs always give the same card.
//
//  The invariant: the ARK score is a function of the repository and its host, never of what a visitor lent. Every
//  input (ScoreInputs, stored with each report) comes from the clone or from facts the host shows anyone. Nothing
//  whose measurability depends on a visitor's credential may be scored. Plan health, which does read the owner's bill,
//  has rules of its own (PlanHealthRuleBook) that this file cannot reach.
//
//  A rule reads one value. Its bands are tried in order; the first that matches decides the factor shown, the points
//  taken and the action filed. To change a rule, a threshold or a weight, edit it here, raise Version and add a line
//  to the changelog. A rule's id is shown beside every factor it produces and is never reused for a different rule.
// =====================================================================================================================

/// <summary>How a band compares the measured value with its threshold.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BandTest>))]
public enum BandTest
{
    /// <summary>value &gt; At</summary>
    Above,
    /// <summary>value ≥ At</summary>
    AtLeast,
    /// <summary>value &lt; At</summary>
    Below,
    /// <summary>value ≤ At</summary>
    AtMost,
    /// <summary>value = At</summary>
    Is,
    /// <summary>value &gt; 0: so many points for each item, up to a cap.</summary>
    PerItem,
    /// <summary>Whatever the value: the last band of a rule, when it says something about every other case.</summary>
    Otherwise,
}

/// <summary>One band of a rule: when the measured value passes its test, the rule takes these points.</summary>
/// <param name="At">The threshold, in the rule's unit. Unused by PerItem and Otherwise.</param>
/// <param name="Points">Points taken; for PerItem, points per item. 0 for a band that only says something.</param>
/// <param name="Tone">For a band that takes nothing: good or neutral. A band that takes points is "warn" below
/// <see cref="ScoreRuleBook.BadFromPoints"/> points and "bad" from there, so its tone is worked out when it applies.</param>
/// <param name="Text">The value shown when the band has fixed words for it ("missing", "none"). It wins over the figure.</param>
/// <param name="Action">The action it files, if any. A {placeholder} is filled in by the scorer.</param>
/// <param name="Why">Why the action matters. A why whose {placeholder} has nothing to fill is left out.</param>
/// <param name="Cap">PerItem: the most the band takes, however many items.</param>
/// <param name="Base">PerItem: points taken before the first item counts.</param>
/// <param name="Only">The band counts only when this also holds, in words. The scorer passes whether it does; when it
/// does not, the band is passed over and the next one is tried.</param>
/// <param name="When">Words for the test, where the generated ones would read badly.</param>
public sealed record Band(BandTest Test, double At, int Points, string Tone = "", string? Text = null, string? Action = null,
    string? Why = null, int Cap = 0, int Base = 0, string? Only = null, string? When = null)
{
    public bool Matches(double value) => Test switch
    {
        BandTest.Above => value > At,
        BandTest.AtLeast => value >= At,
        BandTest.Below => value < At,
        BandTest.AtMost => value <= At,
        BandTest.Is => value == At,
        BandTest.PerItem => value > 0,
        _ => true,
    };

    /// <summary>The points this band takes for the value: fixed, or so many per item up to the cap.</summary>
    public int PointsFor(double value) => Test == BandTest.PerItem ? Math.Min(Cap, Base + Points * (int)value) : Points;

    /// <summary>The most this band can take.</summary>
    public int MaxPoints => Test == BandTest.PerItem ? Cap : Points;

    /// <summary>A band with a threshold the value is compared against, as opposed to a count or a catch-all.</summary>
    public bool HasEdge => Test is BandTest.Above or BandTest.AtLeast or BandTest.Below or BandTest.AtMost;

    private static string Num(double at) => at.ToString("#,0.##", CultureInfo.InvariantCulture);

    /// <summary>The band's test in words, with the rule's unit: "over 6%".</summary>
    public string Describe(string unit) => When ?? Test switch
    {
        BandTest.Above => $"over {Num(At)}{unit}",
        BandTest.AtLeast => $"{Num(At)}{unit} or more",
        BandTest.Below => $"under {Num(At)}{unit}",
        BandTest.AtMost => $"{Num(At)}{unit} or less",
        BandTest.Is => $"exactly {Num(At)}{unit}",
        BandTest.PerItem => "for each one",
        _ => "otherwise",
    };

    /// <summary>The band's test in symbols: "&gt; 6%".</summary>
    public string Short(string unit) => When ?? Test switch
    {
        BandTest.Above => $"> {Num(At)}{unit}",
        BandTest.AtLeast => $"≥ {Num(At)}{unit}",
        BandTest.Below => $"< {Num(At)}{unit}",
        BandTest.AtMost => $"≤ {Num(At)}{unit}",
        BandTest.Is => $"= {Num(At)}{unit}",
        BandTest.PerItem => "each",
        _ => "otherwise",
    };

    /// <summary>What the band takes, in words: "−20", "−30 each, at most −60", "none (shown as good)".</summary>
    public string Effect => Test == BandTest.PerItem
        ? (Base > 0 ? $"−{Base} and −{Points} each, at most −{Cap}" : $"−{Points} each, at most −{Cap}")
        : Points == 0 ? (Tone == "good" ? "none (shown as good)" : "none (shown for information)") : $"−{Points}";

    /// <summary>The band as a factor shows it: "&gt; 30% → −15", "≥ 80% → good", "−30 each, at most −60".</summary>
    public string Label(string unit) => Test == BandTest.PerItem ? Effect
        : $"{Short(unit)} → {(Points > 0 ? $"−{Points}" : Tone == "good" ? "good" : "noted")}";
}

/// <summary>One rule of the rule book.</summary>
/// <param name="Id">Stable. Shown beside each factor the rule produces and used as its anchor on /method/score.</param>
/// <param name="Dimension">The key of the dimension it belongs to.</param>
/// <param name="Label">The factor's label in the report.</param>
/// <param name="Measures">What is measured, in plain words.</param>
/// <param name="Applies">When it applies, in plain words.</param>
/// <param name="Unit">Appended to thresholds when the bands are written out.</param>
/// <param name="Source">The file that computes the value it reads.</param>
/// <param name="Bands">Tried in order; the first that matches decides. When none matches, the rule adds no factor and takes nothing.</param>
/// <param name="Note">Anything else a reader should know: sources, and why a threshold is where it is.</param>
public sealed record ScoreRule(string Id, string Dimension, string Label, string Measures, string Applies, string Unit, string Source,
    IReadOnlyList<Band> Bands, string? Note = null)
{
    /// <summary>The rule's budget: the most points it can take, its largest band or the cap of a per-item band.</summary>
    public int MaxPoints => Bands.Count == 0 ? 0 : Bands.Max(b => b.MaxPoints);

    /// <summary>A rule that can take points is a check. One that can only say something is a note.</summary>
    public bool IsCheck => MaxPoints > 0;

    /// <summary>The first band the value falls in. Bands with an <see cref="Band.Only"/> condition count only when <paramref name="only"/> holds.</summary>
    public Band? Pick(double value, bool only = true) => Bands.FirstOrDefault(b => (b.Only is null || only) && b.Matches(value));
}

/// <param name="Key">The key reports carry; never changed.</param>
/// <param name="Weight">Nominal weight. The nominal weights add up to 100.</param>
public sealed record DimensionRule(string Key, string Name, int Weight, string Measures);

/// <param name="From">The lowest score with this grade.</param>
public sealed record GradeBand(string Grade, int From);

/// <param name="Note">Shown beside the score. {commits} is filled in.</param>
public sealed record ConfidenceRule(string Key, string Level, string When, string Note);

/// <param name="Rules">The ids of the rules the limitation comes from.</param>
public sealed record Limitation(string Title, string Text, IReadOnlyList<string> Rules);

/// <summary>A value a rule reads that is itself worked out from others, with its definition.</summary>
public sealed record Definition(string Term, string Means, string Source);

public sealed record ChangelogEntry(int Version, string Date, string Change);

public static class ScoreRuleBook
{
    // =================================================================================================================
    //  PART 1. THE RULE BOOK
    // =================================================================================================================

    public const int Version = 3;

    /// <summary>Where this rule book lives, for the page and the JSON.</summary>
    public const string File = "Analysis/ScoreRuleBook.cs";

    /// <summary>The reason given for something that needs access nobody lent. Never part of the ARK score; used by Plan health.</summary>
    public const string NotMeasuredReason = "not available without access";

    public static readonly IReadOnlyList<ChangelogEntry> Changelog =
    [
        new(1, "2026-12-05", "Seven dimensions, rules written inline in ReportBuilder.Score.cs."),
        new(2, "2026-12-06",
            "Rules moved into this rule book and rendered at /method/score; scoring is a pure function of the inputs, which every report now stores. " +
            "Footprint added with a nominal weight of 5, taken from Maintainability (15 → 10), so the weights still add up to 100. " +
            "\"Large files only in history\" moved from Maintainability to Footprint and corrected: it now counts blob versions whose path is gone from HEAD, " +
            "where it used to count every version whose content differed from HEAD (so old versions of a README still at HEAD counted as dead weight). " +
            "Unmeasured checks are left out instead of counting as passed: CI configured but no runs reported is now not measured, where it used to be a free pass. " +
            "Scores round halves away from zero (84.5 is 85), where they used to round halves to even (84.5 was 84). " +
            "The share of the overall score is shown as each dimension's effective weight over the total."),
        new(3, "2026-12-06",
            "CI success does not apply to a repository traced with lent access: its runs can be read only with that access, and whether they are depends on " +
            "what the access may read, so two visitors could get two scores. The runs are still shown. " +
            "CI runs none of which passed or failed (all skipped, cancelled or waiting for approval) are now not measured, where they used to read as a 0% success rate."),
    ];

    /// <summary>Why CI success does not apply to a repository traced with lent access.</summary>
    public const string CiLentAccessReason =
        "the runs of a repository traced with lent access can be read only with that access, which another visitor may not lend: they are shown, not scored, so the score is the same whoever traces it";

    // -----------------------------------------------------------------------------------------------------------------
    //  PRINCIPLES. Guarantees every rule below keeps. The first is the one the others serve.
    // -----------------------------------------------------------------------------------------------------------------

    public static readonly IReadOnlyList<string> Principles =
    [
        "The ARK score is a function of the repository and its host, never of what a visitor lent. Every value it reads comes from the clone or from facts the host shows anyone. Nothing whose measurability depends on a visitor's credential may be scored.",
        "One rule book for every repository. No rule reads who owns it, its stars, its language, how popular it is, or who asked for the trace. The host is read only where the host itself sets a limit: GitHub refuses a push with a file over 100 MiB.",
        "Unknown is never scored as good. A check that does not apply is left out. A check that could not be measured takes nothing; its dimension's weight shrinks with it, the gap is filled at the rate the measured checks lost points, and the report lists it with the reason.",
        $"Every point lost is shown, with the id of the rule that took it, the value it read and the band it fell in. There is one cap, and it is written out here: a credential live in the code holds the overall score at {LiveCredentialCap} or below.",
        "AI use is reported and never scored. Code is judged the same way whoever, or whatever, wrote it.",
        "Thresholds are absolute. A repository is measured against the fixed numbers on this page, never curved against other repositories.",
        "The owner's plan and bill never enter the ARK score. They are read only for Plan health, a separate status shown to the visitor who lent access and never stored, so a public badge can neither move with anyone's bill nor reveal it.",
        "Every report records the version of the rule book that scored it, every figure the rules read, and for every rule what it did. Anyone can score a report again and get the same number.",
    ];

    /// <summary>Known limitations, stated honestly, with the rules they come from. They are not corrected for in this version.</summary>
    public static readonly IReadOnlyList<Limitation> Limitations =
    [
        new("One person or two is a cliff",
            "A solo project takes −25 for its bus factor and is spared the checks that need a team. Merge one outside pull request and it is a team: a bus factor of 1 takes −35, the top contributor's share up to −10, one person active in 90 days −8, and a missing SECURITY.md starts costing 5. That moves the overall score by about 4 to 6 points.",
            ["resilience.solo-project", "resilience.bus-factor", "resilience.top-contributor", "resilience.active-90", "security.policy"]),
        new("Commit messages not written in English, or in a script without capitals",
            "Message quality gives +10 for a capital first letter, which a script without capitals never earns, and its subject-length bands (under 8 characters −15, under 15 −5, up to 72 +15, up to 100 nothing, longer −10) were set for English. The vague-word and fix-word lists are English only. That cuts both ways: a vague message in another language is not caught, and a fix described in another language is not counted as one.",
            ["craft.message-quality", "craft.vague-messages", "reliability.fix-share", "reliability.quick-corrections"]),
        new("Archived and finished projects",
            "A project that is done keeps losing Vitality for its last commit (up to −60), and once its authors move on its files count as orphaned (up to −15). The archived flag is shown, and not scored.",
            ["vitality.last-commit", "resilience.orphaned-files", "vitality.archived"]),
        new("Private and closed-team repositories",
            "The checklist asks for things a closed team may not need: a licence (3), a security policy (2), a contributing guide (1), a code of conduct (1), issue and pull request templates (1) and CODEOWNERS (1), 9 of the checklist's 25 (23 when there is no lockfile item).",
            ["craft.checklist", "security.policy"]),
        new("Monorepos and popular repositories",
            "More stale branches than 20 cost 4, and a busy repository collects them. Hidden coupling is read from the top 15 pairs only, so a large repository reaches the top band easily. The largest-file rule (over 3,000 lines) also catches generated files kept under ordinary names. In a repository of one or two files, the bus factor is decided by those files alone.",
            ["craft.stale-branches", "maintainability.hidden-coupling", "maintainability.largest-file", "resilience.bus-factor"]),
        new("Conventions it cannot see",
            "Review in Gerrit or Phabricator leaves no pull-request reference in git. CI configured outside the repository is not seen. Tests written inline beside the code, as Rust's #[cfg(test)] modules, are not test files.",
            ["craft.pull-requests", "reliability.ci", "testing.tests-in-ci", "testing.test-files", "testing.test-share"]),
        new("Facts counted more than once",
            "Missing CI costs Reliability 20, Testing 10 and a checklist item. A missing SECURITY.md, a missing dependency bot and missing tests each count twice: once on their own and once in the checklist.",
            ["reliability.ci", "testing.tests-in-ci", "craft.checklist", "security.policy", "security.dependency-bot", "testing.test-files"]),
        new("Squash merges and vendored code",
            "A squash-merge workflow turns each pull request into one commit, so commits read larger and corrections made during review are not seen. Vendored and generated code is left out only where its path gives it away (vendor/, node_modules/, third_party/, lockfiles, minified files).",
            ["maintainability.giant-commits", "maintainability.median-commit-size", "reliability.quick-corrections"]),
    ];

    // -----------------------------------------------------------------------------------------------------------------
    //  GRADES, TONES, PRIORITIES, THE CAP AND ROUNDING
    // -----------------------------------------------------------------------------------------------------------------

    public static readonly IReadOnlyList<GradeBand> Grades =
    [
        new("A+", 93), new("A", 85), new("B", 75), new("C", 62), new("D", 48), new("F", 0),
    ];

    public static string Grade(int score)
    {
        foreach (var g in Grades)
            if (score >= g.From) return g.Grade;
        return Grades[^1].Grade;
    }

    /// <summary>Every rounding in scoring takes halves away from zero: 84.5 is 85.</summary>
    public const MidpointRounding Rounding = MidpointRounding.AwayFromZero;

    public static double Round(double value, int decimals = 0) => Math.Round(value, decimals, Rounding);

    /// <summary>A deduction of this many points or more is shown as bad; a smaller one as a warning.</summary>
    public const int BadFromPoints = 15;

    public static string ToneOf(int points) => points >= BadFromPoints ? "bad" : "warn";

    /// <summary>Actions are ranked 1 (first) to 3 by the points behind them.</summary>
    public const int FirstPriorityFromPoints = 20, SecondPriorityFromPoints = 8;

    public static int PriorityOf(int points) => points >= FirstPriorityFromPoints ? 1 : points >= SecondPriorityFromPoints ? 2 : 3;

    /// <summary>A credential of critical or high severity live at HEAD, outside tests, holds the overall score at this or below.</summary>
    public const int LiveCredentialCap = 69;

    /// <summary>At most this many actions are listed under "What to do next".</summary>
    public const int MaxActions = 8;

    // -----------------------------------------------------------------------------------------------------------------
    //  THE COVERAGE RULE AND THE FORMULA
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Below this coverage a dimension is not measured: its effective weight is 0.</summary>
    public const double CoverageFloor = 0.5;

    public const string Measured = "measured", NotApplicable = "not-applicable", NotMeasured = "not-measured";

    public static readonly IReadOnlyList<string> Coverage =
    [
        "A check is a rule that can take points. A rule that can only say something (worth 0 in every band) is a note: it is shown, and it is not a check.",
        "A rule's budget is its largest possible deduction: its largest band, or the cap of a per-item band.",
        "Every rule ends in one of three states. Measured: it read its value. Does not apply: the question does not arise for this repository (a solo project has no second maintainer; a repository without manifests needs no dependency bot); it is left out and changes nothing. Not measured: the question arises but the host gave no answer (no CI runs reported) or the history was not read to the end (the secret scan stopped at its time budget).",
        "A rule read over only part of the history counts as measured for the share it read: with 9,000 of 10,000 commits scanned, 90% of its budget is measured.",
        "Needs a visitor's access: no such rule is allowed in the ARK score at all. CI runs are read for anyone only where the repository is public; for a repository traced with lent access, CI success does not apply (its runs are shown, not scored).",
        "Coverage = measured budget ÷ budget of the rules that apply. It is used only for a dimension with something not measured; every other dimension is scored exactly as in version 1.",
        "For such a dimension: score = 100 − points lost × applicable budget ÷ measured budget, so the gap is filled at the rate the measured checks lost points, not with a perfect score. Effective weight = nominal weight × coverage.",
        $"The floor: below {CoverageFloor:0%} coverage the dimension is shown as not measured, with an effective weight of 0.",
        $"Testing has a weight of 0 when there are fewer than {MinCodeFiles} source files: there is too little code to judge testing, and its weight is shared among the others.",
    ];

    /// <summary>The formula end to end, in the order it is worked.</summary>
    public static readonly IReadOnlyList<string> Formula =
    [
        "Each dimension starts at 100.",
        "Each rule that applies reads its value; the first band the value falls in takes its points (a per-item band takes so many for each item, up to its cap).",
        "Coverage: a dimension with a rule not measured scores 100 − lost × applicable budget ÷ measured budget. Otherwise it scores 100 − lost.",
        "Clamp: the dimension's score is held between 0 and 100. Its whole-number score and grade are rounded from that, halves away from zero.",
        $"Effective weight: nominal × coverage, or the nominal weight when everything was measured; 0 below the {CoverageFloor:0%} floor, and 0 for Testing with fewer than {MinCodeFiles} source files.",
        "Share: effective weight ÷ the sum of all effective weights.",
        "Weighted mean: Σ (clamped score × share). Kept to two decimals as the raw overall score.",
        "Rounding: the raw overall score rounded to a whole number, halves away from zero (84.5 is 85).",
        $"The cap: with a credential live in the code, the overall score is at most {LiveCredentialCap}.",
        "Grade: read from the bands below.",
    ];

    // -----------------------------------------------------------------------------------------------------------------
    //  CONFIDENCE
    // -----------------------------------------------------------------------------------------------------------------

    public const int LowConfidenceBelowCommits = 30, MediumConfidenceBelowCommits = 150;
    /// <summary>With this share of the nominal weight not carried by measured points (1 − Σ effective ÷ Σ nominal), confidence is low.</summary>
    public const double LowConfidenceFromUncovered = 0.25;

    public static readonly IReadOnlyList<ConfidenceRule> Confidence =
    [
        new("few-commits", "low", $"fewer than {LowConfidenceBelowCommits} commits", "Only {commits} commits: too little history for the score to mean much yet."),
        new("short-history", "medium", $"fewer than {MediumConfidenceBelowCommits} commits", "A short history: trends and ratios are based on a small sample."),
        new("little-measured", "low", $"{LowConfidenceFromUncovered:0%} or more of the overall score's nominal weight is not carried by measured points, or a dimension is below the {CoverageFloor:0%} floor and left out", "{checks} not measured, or read over part of the history: {share} of the points at stake."),
        new("not-all-measured", "medium", "any check not measured, or read over part of the history", "{checks} not measured, or read over part of the history: {share} of the points at stake."),
        new("complete", "high", "otherwise", "Based on the complete history."),
    ];

    private static ConfidenceRule ConfidenceRuleFor(string key) => Confidence.Single(c => c.Key == key);

    // -----------------------------------------------------------------------------------------------------------------
    //  THE DIMENSIONS
    // -----------------------------------------------------------------------------------------------------------------

    public static readonly IReadOnlyList<DimensionRule> Dimensions =
    [
        new("security", "Security", 20, "Credentials in the code and its history, credential files, signed commits, a security policy and a dependency update bot."),
        new("reliability", "Reliability", 15, "How often changes are reverted or repaired, merge conflicts left in the code, and continuous integration."),
        new("maintainability", "Maintainability", 10, "Commit sizes, debt markers, silenced warnings, rework, very large source files, hidden coupling, and files that should not be in git."),
        new("resilience", "Team resilience", 15, "Whether the knowledge of the code survives any one person leaving."),
        new("vitality", "Vitality", 10, "Whether the repository is alive: recent commits, the trend, and releases."),
        new("craft", "Craft", 10, "Commit messages, the repository checklist, review through pull requests, and tidy branches."),
        new("testing", "Testing", 15, "How much of the code is tests, whether tests change with the code, skipped tests, and whether they run automatically."),
        new("footprint", "Footprint", 5, "What the repository weighs to keep and to clone: its packed history, large files left only in history, and very large files at HEAD. Read from the clone alone, so it is always fully measured, on every host."),
    ];

    public static DimensionRule DimensionOf(string key) => Dimensions.Single(d => d.Key == key);

    // -----------------------------------------------------------------------------------------------------------------
    //  THRESHOLDS THAT DECIDE WHEN A RULE APPLIES
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Below this many source files there is too little code to expect CI or to judge testing.</summary>
    public const int MinCodeFiles = 3;
    public const int SigningFromCommits = 50;
    public const int ReleasesFromCommits = 200;
    public const int PullRequestsFromPeople = 3, PullRequestsFromCommits = 50;
    /// <summary>Over this many days since the last commit, a repository is dormant: recent activity is not asked of its people.</summary>
    public const int DormantAfterDays = 365;
    public const int OneAndDoneFromPeople = 10;
    public const int NewcomersAfterDays = 730;
    public const int TrendFromCommits = 10;
    public const int UnreleasedAfterDays = 365;

    /// <summary>GitHub's advice on repository size: ideally under 1 GB, and under 5 GB strongly recommended.</summary>
    public const double RepoIdealGb = 1, RepoStrongGb = 5;
    /// <summary>GitHub warns on a pushed file larger than 50 MiB and refuses one larger than 100 MiB.</summary>
    public const int FileWarnMiB = 50, FileBlockMiB = 100;
    /// <summary>Large files gone from HEAD but kept in history: past this, Footprint takes points.</summary>
    public const int HistoryOnlyLargeFilesMb = 50, HistoryOnlyHeavyMb = 500;

    // -----------------------------------------------------------------------------------------------------------------
    //  WHAT THE INPUTS MEAN. Values a rule reads that are themselves worked out from others.
    // -----------------------------------------------------------------------------------------------------------------

    public static readonly IReadOnlyList<Definition> Definitions =
    [
        new("Person", "One contributor after folding name and e-mail variants together (matching address, GitHub login or full name). Bots are left out.", "Analysis/HistoryReader.cs, Analysis/ReportBuilder.People.cs"),
        new("Solo project", "One person or none: TotalPeople ≤ 1, bots excluded.", "Analysis/ReportBuilder.People.cs"),
        new("Dormant", $"No commit for over {DormantAfterDays} days.", "Analysis/ReportBuilder.cs (BuildActivity)"),
        new("Source file", "A file at HEAD whose path and extension say it is code, not a test, documentation, configuration, a generated file or an asset.", "Analysis/PathClassifier.cs"),
        new("Lines of code (kloc)", "Lines of source and test files at HEAD, in thousands.", "Analysis/HeadSnapshotReader.cs"),
        new("Giant commit", "A commit by a person that changes over 2,000 lines, or over 100 files, generated files, lockfiles and binaries left out.", "Analysis/ReportBuilder.Code.cs (BuildQuality)"),
        new("Commit size", "Lines added and deleted by a commit by a person, generated files, lockfiles and binaries left out.", "Analysis/ReportBuilder.cs (EffectiveLines)"),
        new("Rework", "Lines deleted from a file within 21 days of lines being added to it, renames followed, as a share of all lines added.", "Analysis/ReportBuilder.cs (WalkFiles)"),
        new("Hidden coupling", "Two files that changed together in 5 or more commits, at least half of the times either changed; a test pairs only with a test. Only the top 15 pairs are kept, pairs across modules first.", "Analysis/ReportBuilder.Code.cs (BuildCoupling)"),
        new("Revert", "A commit that reverts another: git's \"This reverts commit\" line, or a subject starting \"Revert\".", "Analysis/HistoryReader.cs (CommitClassifier)"),
        new("Fix", "A commit whose Conventional Commits type is fix, bugfix or hotfix, or whose subject reads as a fix (fix, bug, patch, resolve and the like, in English).", "Analysis/HistoryReader.cs (CommitClassifier)"),
        new("Quick correction", "A commit by the same person within 30 minutes of their previous one, touching a file it touched, that reads as a fix, is vague, or says oops, typo, forgot and the like.", "Analysis/ReportBuilder.Risk.cs (BuildReliability)"),
        new("Message score", "Out of 100: start at 55; subject length under 8 characters −15, under 15 −5, up to 72 +15, up to 100 nothing, longer −10; +10 for a capital first letter or a Conventional Commits prefix; +10 for a body over 20 characters (else +5 for a change of 20 lines or fewer); +10 for an issue or pull request reference; −30 when vague; −5 for a full stop at the end; −10 for WIP.", "Analysis/HistoryReader.cs (CommitClassifier)"),
        new("Vague message", "A subject of at most two words, all from a list of vague English words (fix, update, wip, changes, stuff…), naming nothing it touched.", "Analysis/HistoryReader.cs (CommitClassifier)"),
        new("Pull request share", "Commits on the default branch's first-parent line whose subject references a pull or merge request, as a share of that line.", "Analysis/ReportBuilder.Code.cs (BuildQuality)"),
        new("Bus factor", "Take away the people who know the most files, one at a time, until over half of the source files have nobody left who knows them. Knowing a file follows the degree-of-authorship model: creating it, and changing it often against others' changes.", "Analysis/ReportBuilder.People.cs (BuildBusFactor)"),
        new("Orphaned file", "A source file whose every author has made no commit for over 365 days.", "Analysis/ReportBuilder.People.cs (BuildBusFactor)"),
        new("Stale branch", "A branch other than the default with no commit for over 90 days.", "Analysis/ReportBuilder.Risk.cs (BuildHygiene)"),
        new("Checklist", "README 3, licence 3, .gitignore 2, CI 3, tests 3, security policy 2, contributing guide 1, code of conduct 1, CODEOWNERS 1, changelog 1, formatter or linter config 1, lockfile 2 (only with dependency manifests), dependency bot 1, issue or pull request templates 1. The score is the weight present over the weight asked.", "Analysis/ReportBuilder.Risk.cs (BuildHygiene)"),
        new("Credential", "A value matched by a secret-scanner rule in an added line of any diff. Critical or high severity counts as a credential, medium and low as possible ones. Live at HEAD: the same value is still in a file at HEAD.", "Analysis/SecretScanner.cs, Analysis/PatchScanner.cs, Analysis/HeadSnapshotReader.cs"),
        new("Large files only in history", "Blob versions among the 300 largest of 100 KB or more in the whole history, whose path is not a file at HEAD. Summed uncompressed.", "Analysis/HeadSnapshotReader.cs (WeighBlobs), Analysis/ReportBuilder.Score.cs"),
    ];

    // -----------------------------------------------------------------------------------------------------------------
    //  THE RULES. One record per check or note, grouped by dimension in the order the report shows them.
    // -----------------------------------------------------------------------------------------------------------------

    private static Band Over(double at, int points, string? action = null, string? why = null, string? only = null, string? when = null) =>
        new(BandTest.Above, at, points, Action: action, Why: why, Only: only, When: when);
    private static Band From(double at, int points, string? action = null, string? why = null, string? only = null, string? when = null) =>
        new(BandTest.AtLeast, at, points, Action: action, Why: why, Only: only, When: when);
    private static Band Under(double at, int points, string? action = null, string? why = null, string? only = null) =>
        new(BandTest.Below, at, points, Action: action, Why: why, Only: only);
    private static Band UpTo(double at, int points, string? text = null, string? action = null, string? why = null, string? only = null) =>
        new(BandTest.AtMost, at, points, Text: text, Action: action, Why: why, Only: only);
    private static Band Exactly(double at, int points, string? text = null, string? action = null, string? why = null, string? only = null, string? when = null) =>
        new(BandTest.Is, at, points, Text: text, Action: action, Why: why, Only: only, When: when);
    private static Band Each(int points, int cap, string? action = null, string? why = null, int @base = 0) =>
        new(BandTest.PerItem, 0, points, Action: action, Why: why, Cap: cap, Base: @base);
    private static Band Always(int points, string? text = null) => new(BandTest.Otherwise, 0, points, Text: text);

    // Bands that take nothing: shown as good, or for information.
    private static Band GoodFrom(double at, string? when = null) => new(BandTest.AtLeast, at, 0, "good", When: when);
    private static Band GoodIf(double at, string? text = null, string? when = null) => new(BandTest.Is, at, 0, "good", Text: text, When: when);
    private static Band GoodElse(string? text = null, string? only = null) => new(BandTest.Otherwise, 0, 0, "good", Text: text, Only: only);
    private static Band NoteFrom(double at, string? when = null) => new(BandTest.AtLeast, at, 0, "neutral", When: when);
    private static Band NoteOver(double at, string? when = null) => new(BandTest.Above, at, 0, "neutral", When: when);
    private static Band NoteElse(string? text = null) => new(BandTest.Otherwise, 0, 0, "neutral", Text: text);

    private static ScoreRule Rule(string id, string label, string measures, string applies, string unit, string source, params Band[] bands) =>
        new(id, id[..id.IndexOf('.')], label, measures, applies, unit, source, bands);

    private const string AlwaysApplies = "always";
    private const string Serious = "critical or high severity";

    private const string SrcSecrets = "Analysis/PatchScanner.cs and Analysis/SecretScanner.cs (every added line of every diff); live at HEAD from Analysis/HeadSnapshotReader.cs; counted in Analysis/ReportBuilder.Risk.cs";
    private const string SrcSecurity = "Analysis/ReportBuilder.Risk.cs (BuildSecurity)";
    private const string SrcReliability = "Analysis/ReportBuilder.Risk.cs (BuildReliability); commit types from Analysis/HistoryReader.cs";
    private const string SrcConflicts = "Analysis/HeadSnapshotReader.cs (at HEAD), Analysis/PatchScanner.cs (in history); counted in Analysis/ReportBuilder.Risk.cs";
    private const string SrcCi = "Analysis/PathClassifier.cs (CI files at HEAD), Analysis/ReportBuilder.Risk.cs";
    private const string SrcCiRuns = "Services/ProviderClient.cs (the workflow runs the host reports)";
    private const string SrcQuality = "Analysis/ReportBuilder.Code.cs (BuildQuality)";
    private const string SrcHeadLines = "Analysis/HeadSnapshotReader.cs (line signals at HEAD), Analysis/ReportBuilder.Code.cs";
    private const string SrcCode = "Analysis/ReportBuilder.Code.cs (BuildCode)";
    private const string SrcHygiene = "Analysis/ReportBuilder.Risk.cs (BuildHygiene)";
    private const string SrcPeople = "Analysis/ReportBuilder.People.cs";
    private const string SrcActivity = "Analysis/ReportBuilder.cs (BuildActivity, BuildReleases)";
    private const string SrcProvider = "Services/ProviderClient.cs (the host's public repository facts)";
    private const string SrcMessages = "Analysis/HistoryReader.cs (CommitClassifier), Analysis/ReportBuilder.Code.cs";
    private const string SrcAi = "Services/AiContributionService.cs";
    private const string SrcTests = "Analysis/ReportBuilder.Code.cs (BuildTests)";
    private const string SrcPack = "Analysis/HistoryReader.cs (git count-objects -v, size-pack, on the trace's full bare clone)";
    private const string SrcBlobs = "Analysis/HeadSnapshotReader.cs (WeighBlobs; ls-tree at HEAD), summed in Analysis/ReportBuilder.Score.cs";
    private const string SrcTree = "Analysis/HeadSnapshotReader.cs (ls-tree -l at HEAD)";

    // ---- Security ----

    public static readonly ScoreRule LiveCredentials = Rule("security.live-credentials", "Credentials live at HEAD",
        $"Credentials of {Serious} found by the secret scan that are still in the code at HEAD, outside test and example paths.", AlwaysApplies, "", SrcSecrets,
        Each(30, 60, "Revoke and rotate the credentials that are still in the code",
            "They are readable by anyone who can read the repository. Rotate first, then remove them and move them to a secret store."));

    public static readonly ScoreRule PossibleCredentials = Rule("security.possible-credentials", "Possible credentials at HEAD",
        "Other credential-shaped values still in the code at HEAD (medium or low severity), outside test and example paths.", AlwaysApplies, "", SrcSecrets,
        Each(12, 30, "Review the hard-coded values flagged at HEAD",
            "Each is a password-shaped value assigned in code. Confirm or dismiss them, and move the real ones to configuration."));

    public static readonly ScoreRule BuriedCredentials = Rule("security.buried-credentials", "Credentials buried in history",
        $"Credentials of {Serious} that were committed and later removed, outside test and example paths.", AlwaysApplies, "", SrcSecrets,
        Each(8, 30, "Rotate credentials that were committed in the past",
            "Deleting a secret in a later commit does not remove it: every clone still has it. Treat each as leaked."));

    public static readonly ScoreRule BuriedPossibleCredentials = Rule("security.buried-possible-credentials", "Possible credentials in history",
        "Other credential-shaped values committed and later removed, outside test and example paths.", AlwaysApplies, "", SrcSecrets,
        Each(3, 12));

    public static readonly ScoreRule TestCredentials = Rule("security.test-credentials", "Credential-shaped values in tests and docs",
        "Credential-shaped values found in test, example and documentation paths, live or buried. Usually fixtures, so they cost little.", AlwaysApplies, "", SrcSecrets,
        Each(1, 5));

    public static readonly ScoreRule NoCredentials = Rule("security.no-credentials", "Credentials found in any commit",
        "Shown when the secret scan found nothing in any commit it read.", "only when nothing was found", "", SrcSecrets,
        GoodElse());

    public static readonly ScoreRule CredentialFixtures = Rule("security.credential-fixtures", "Credential-style files among tests and examples",
        "Files named like credentials (.env, key files, keystores) in test and example paths. Shown, not scored.", AlwaysApplies, "", SrcSecurity,
        NoteOver(0, "one or more"));

    public static readonly ScoreRule CredentialFiles = Rule("security.credential-files", "Credential files at HEAD",
        "Files named like credentials (.env, key files, keystores) in the tree at HEAD, outside test and example paths.", AlwaysApplies, "", SrcSecurity,
        Each(10, 25, "Take credential files out of the repository",
            "Files such as .env, key files and keystores belong in a secret store, with a pattern in .gitignore."));

    public static readonly ScoreRule CredentialFilesInHistory = Rule("security.credential-files-history", "Credential files in history",
        "Files named like credentials that were committed and later removed, outside test and example paths.", AlwaysApplies, "", SrcSecurity,
        Each(3, 10));

    public static readonly ScoreRule SignedCommits = Rule("security.signed-commits", "Signed commits",
        "The share of commits that carry a signature.", AlwaysApplies, "%", SrcSecurity,
        GoodFrom(80),
        Under(5, 4, only: $"with {SigningFromCommits} or more commits"),
        NoteElse());

    public static readonly ScoreRule SecurityPolicy = Rule("security.policy", "Security policy",
        "Whether the repository has a SECURITY.md telling people how to report a vulnerability.", "not for a solo project without one", "", SrcSecurity,
        Exactly(0, 5, "missing", "Add a SECURITY.md", "It tells people how to report a vulnerability without opening a public issue.",
            only: "not for a solo project", when: "missing"),
        GoodIf(1, "present", "present"));

    public static readonly ScoreRule DependencyBot = Rule("security.dependency-bot", "Dependency update bot",
        "Whether Dependabot or Renovate is configured.", "only when the repository has dependency manifests", "", SrcSecurity,
        Exactly(0, 5, "none", "Turn on Dependabot or Renovate", "Known-vulnerable dependencies are the most common way in, and a bot keeps them moving.", when: "none"),
        GoodElse("configured"));

    // ---- Reliability ----

    public static readonly ScoreRule RevertRate = Rule("reliability.revert-rate", "Revert rate",
        "The share of non-merge commits that revert an earlier one.", AlwaysApplies, "%", SrcReliability,
        Over(6, 20, "Find out why so many changes are reverted", "More than one change in sixteen is being backed out. Look at what the reverted commits have in common."),
        Over(3, 12),
        Over(1, 5),
        GoodElse());

    public static readonly ScoreRule FixShare = Rule("reliability.fix-share", "Share of commits that are fixes",
        "The share of non-merge commits that are fixes.", AlwaysApplies, "%", SrcReliability,
        Over(50, 15, "Shift effort from fixing to preventing", "Over half of the work is repair. The fix magnets below show where a test or a redesign would pay back fastest."),
        Over(35, 8),
        NoteElse());

    public static readonly ScoreRule QuickCorrections = Rule("reliability.quick-corrections", "Quick corrections",
        "The share of commits by people that are quick corrections of the one before.", AlwaysApplies, "%", SrcReliability,
        Over(12, 10, "Run the build and tests before pushing", "Many commits are immediate corrections of the one before. A pre-commit hook or a draft pull request would catch them."),
        Over(5, 5));

    public static readonly ScoreRule ConflictsAtHead = Rule("reliability.conflicts-at-head", "Unresolved merge conflicts at HEAD",
        "Merge conflict markers left in files at HEAD.", AlwaysApplies, "", SrcConflicts,
        Over(0, 15, "Resolve the merge conflict markers left in the code", "Conflict markers at HEAD mean a file that is broken right now.", when: "one or more"));

    public static readonly ScoreRule ConflictsInHistory = Rule("reliability.conflicts-in-history", "Merge conflicts committed in the past",
        "Commits that added merge conflict markers, since resolved.", "only when none are left at HEAD", "", SrcConflicts,
        Each(1, 6, @base: 2));

    public static readonly ScoreRule ContinuousIntegration = Rule("reliability.ci", "Continuous integration",
        "Whether any CI system is configured in the repository (GitHub Actions, GitLab CI, Azure Pipelines and others).", AlwaysApplies, "", SrcCi,
        Exactly(0, 20, "none", "Set up continuous integration", "Without it, nothing checks that the default branch still builds.",
            only: $"with {MinCodeFiles} or more source files", when: "none"),
        GoodFrom(1, "one or more"));

    public static readonly ScoreRule CiSuccess = Rule("reliability.ci-success", "CI success rate",
        "The share of recent workflow runs that succeeded, as the host reports them.",
        "only when CI is configured and the repository is traced without lent access; not measured when the host reports no runs, or none that passed or failed", "%", SrcCiRuns,
        Under(70, 15, "Stabilise the pipeline", "A pipeline that fails a third of the time is ignored. Fix or quarantine the flaky jobs."),
        Under(85, 8),
        GoodElse());

    // ---- Maintainability ----

    public static readonly ScoreRule GiantCommits = Rule("maintainability.giant-commits", "Giant commits",
        "The share of commits by people that are giant.", AlwaysApplies, "%", SrcQuality,
        Over(15, 12, "Break work into smaller commits", "Very large commits cannot be reviewed or bisected."),
        Over(5, 6),
        GoodElse());

    public static readonly ScoreRule MedianCommitSize = Rule("maintainability.median-commit-size", "Median commit size",
        "The median size of a commit by a person.", AlwaysApplies, " lines", SrcQuality,
        Over(200, 6),
        NoteElse());

    public static readonly ScoreRule DebtDensity = Rule("maintainability.debt-density", "TODO / FIXME / HACK density",
        "TODO, FIXME and HACK markers at HEAD per 1,000 lines of source and test code.", AlwaysApplies, " per 1,000 lines", SrcHeadLines,
        Over(15, 10, "Burn down the oldest TODO and FIXME markers", "They are debt nobody has scheduled."),
        Over(5, 5),
        GoodElse(only: "with source code to measure"));

    public static readonly ScoreRule SilencedWarnings = Rule("maintainability.silenced-warnings", "Silenced warnings",
        "Suppressions at HEAD (pragma disable, eslint-disable, noqa, @SuppressWarnings and the like) per 1,000 lines of source and test code.", AlwaysApplies, " per 1,000 lines", SrcHeadLines,
        Over(10, 10, "Fix the warnings that are being silenced", "Each suppression is a warning someone chose not to hear."),
        Over(3, 5));

    public static readonly ScoreRule Rework = Rule("maintainability.rework", "Rework within three weeks",
        "Rework as a share of lines added.", AlwaysApplies, "%", SrcQuality,
        Over(40, 10),
        Over(25, 5),
        NoteElse());

    public static readonly ScoreRule LargestFile = Rule("maintainability.largest-file", "Largest source file",
        "The line count of the largest source or test file at HEAD.", AlwaysApplies, " lines", SrcCode,
        Over(3000, 5, "Split {file}", "A file this large is hard to hold in one head, and usually a hotspot."));

    public static readonly ScoreRule HiddenCoupling = Rule("maintainability.hidden-coupling", "Hidden coupling across modules",
        "Pairs of files in different modules among the hidden-coupling pairs.", AlwaysApplies, " pairs", SrcCode,
        From(10, 8, "Untangle the modules that always change together", "Files in different modules that change in the same commit share a concept the design does not name."),
        From(5, 5));

    public static readonly ScoreRule JunkFiles = Rule("maintainability.junk-files", "Files that should be ignored",
        "Build output, dependencies and local files committed at HEAD (bin/, node_modules/, .DS_Store and the like).", AlwaysApplies, "", SrcHygiene,
        Over(50, 8, "Remove build output and local files, and ignore them", "They bloat every clone and cause meaningless diffs."),
        Over(0, 3));

    // ---- Team resilience ----

    public static readonly ScoreRule SoloProject = Rule("resilience.solo-project", "Bus factor",
        "A project with one person: the bus factor is 1 by definition.", "only for a solo project", "", SrcPeople,
        Always(25, "1 (a solo project)"));

    public static readonly ScoreRule BusFactor = Rule("resilience.bus-factor", "Bus factor",
        "The bus factor.", "not for a solo project", "", SrcPeople,
        UpTo(1, 35, "1", "Spread knowledge of the code beyond one person",
            "If {person} left, most files would have nobody who knows them. Pair on reviews and rotate ownership."),
        Exactly(2, 18, action: "Grow a third maintainer", why: "Two people hold the knowledge of most of the code."),
        Exactly(3, 8),
        GoodElse());

    public static readonly ScoreRule TopContributor = Rule("resilience.top-contributor", "Commits by the top contributor",
        "The share of commits by people made by the person with the most.", "not for a solo project", "%", SrcPeople,
        Over(80, 10),
        Over(60, 5),
        NoteElse());

    public static readonly ScoreRule OrphanedFiles = Rule("resilience.orphaned-files", "Files whose authors have gone",
        "The share of source files that are orphaned.", AlwaysApplies, "%", SrcPeople,
        Over(30, 15, "Adopt the orphaned code", "Nobody who wrote these files has committed in over a year. Assign owners before they need changing in a hurry."),
        Over(10, 7));

    public static readonly ScoreRule ActiveRecently = Rule("resilience.active-90", "People active in the last 90 days",
        "People who made a commit in the last 90 days.", $"not for a dormant repository (no commit for over {DormantAfterDays} days)", "", SrcPeople,
        Exactly(0, 15, "0"),
        Exactly(1, 8, "1", only: "not for a solo project"),
        NoteElse());

    public static readonly ScoreRule OneAndDone = Rule("resilience.one-and-done", "Contributors with a single commit",
        "The share of people who made exactly one commit. Shown, not scored.", $"only with {OneAndDoneFromPeople} or more people", "%", SrcPeople,
        NoteElse());

    public static readonly ScoreRule Newcomers = Rule("resilience.newcomers", "New contributors in the last year",
        "People whose first commit was in the last twelve months.", AlwaysApplies, "", SrcPeople,
        GoodFrom(1, "one or more"),
        new Band(BandTest.Otherwise, 0, 5, Text: "0", Only: $"for a repository over {NewcomersAfterDays} days old that is not a solo project", When: "none"));

    // ---- Vitality ----

    public static readonly ScoreRule LastCommit = Rule("vitality.last-commit", "Last commit",
        "Days since the most recent commit (commits dated in the future are left out).", AlwaysApplies, " days", SrcActivity,
        Over(730, 60), Over(365, 45), Over(180, 30), Over(90, 15), Over(30, 5),
        GoodElse());

    public static readonly ScoreRule Trend = Rule("vitality.trend", "Activity, last six months against the six before",
        "The change in the number of commits, the last six months against the six months before.", "only when either half-year has a commit", "%", SrcActivity,
        UpTo(-50, 10, only: $"with {TrendFromCommits} or more commits in the six months before"),
        NoteElse());

    public static readonly ScoreRule UnreleasedWork = Rule("vitality.unreleased-work", "Unreleased work",
        "Commits on the default branch since the last tag.", $"only when the last tag is over {UnreleasedAfterDays} days old", "", SrcActivity,
        Over(20, 8, "Cut a release", "There is over a year of work on the default branch that no release contains."));

    public static readonly ScoreRule Releases = Rule("vitality.releases", "Releases",
        "Release tags, and how often they are cut.", "whenever unreleased work takes no points", "", SrcActivity,
        Exactly(0, 5, "no tags", "Tag releases", "Tags tell users which commit is safe to depend on, and make a changelog possible.",
            only: $"with {ReleasesFromCommits} or more commits", when: "no tags"),
        GoodFrom(1, "one or more tags"));

    public static readonly ScoreRule Archived = Rule("vitality.archived", "Archived",
        "Whether the owner has archived the repository, as the host's public facts say. Shown, not scored.", "only when archived", "", SrcProvider,
        new Band(BandTest.Otherwise, 0, 0, "neutral", "the owner has marked this repository read-only"));

    // ---- Craft ----

    public static readonly ScoreRule MessageQuality = Rule("craft.message-quality", "Commit message quality",
        "The average message score of commits by people, out of 100.", "only when people (not bots) made commits", "/100", SrcMessages,
        Under(50, 20, "Write commit messages that say why", "Most messages here would not help someone reading the log in a year."),
        Under(65, 10),
        Under(75, 4),
        GoodElse());

    public static readonly ScoreRule VagueMessages = Rule("craft.vague-messages", "Vague messages (“fix”, “update”, “wip”)",
        "The share of commits by people with a vague message.", "only when people (not bots) made commits", "%", SrcMessages,
        Over(15, 8),
        Over(5, 4));

    public static readonly ScoreRule Checklist = Rule("craft.checklist", "Repository checklist",
        "The weighted share of the repository checklist that is present.", AlwaysApplies, "%", SrcHygiene,
        Under(40, 20, "Add the basics a repository is expected to have", "Missing: {missing}."),
        Under(60, 12, "Complete the repository checklist", "Missing: {missing}."),
        Under(80, 5),
        GoodElse());

    public static readonly ScoreRule PullRequests = Rule("craft.pull-requests", "Changes landing through pull requests",
        "The pull request share.", AlwaysApplies, "%", SrcQuality,
        Under(20, 8, "Land changes through pull requests", "Most commits reach the default branch without a review trail.",
            only: $"for {PullRequestsFromPeople} or more people with {PullRequestsFromCommits} or more commits"),
        GoodFrom(50));

    public static readonly ScoreRule StaleBranches = Rule("craft.stale-branches", "Stale branches",
        "Stale branches.", AlwaysApplies, "", SrcHygiene,
        Over(20, 4, "Delete merged and abandoned branches", "They hide the branches that matter."));

    public static readonly ScoreRule ConventionalCommits = Rule("craft.conventional-commits", "Conventional Commits",
        "The share of non-merge commits that follow the Conventional Commits format. Shown when most do; never scored.", AlwaysApplies, "%", SrcQuality,
        GoodFrom(60));

    public static readonly ScoreRule AiDeclared = Rule("craft.ai-declared", "Commits that declare an AI agent (not scored)",
        "The share of commits that declare an AI agent, read by the AI contribution rule book (/method/ai). AI use is reported and never scored.",
        "only when a commit declares an agent", "%", SrcAi,
        NoteElse());

    // ---- Testing ----

    public static readonly ScoreRule TooLittleCode = Rule("testing.too-little-code", "Source code",
        $"Fewer than {MinCodeFiles} source files: too little to judge testing, so Testing's weight is 0.", $"only with fewer than {MinCodeFiles} source files", "", SrcTests,
        NoteElse("too little to judge testing"));

    public static readonly ScoreRule TestFiles = Rule("testing.test-files", "Test files",
        "Whether there is any test file at HEAD.", $"only with {MinCodeFiles} or more source files", "", SrcTests,
        Exactly(0, 60, "none", "Start a test suite", "There is not one test file. Begin with the fix magnets: the files that break most.", when: "none"));

    public static readonly ScoreRule TestShare = Rule("testing.test-share", "Share of code that is tests",
        "Lines of test code as a share of source and test code at HEAD.", "only when there are test files", "%", SrcTests,
        Under(5, 25, "Grow the test suite", "Tests are a sliver of the code base."),
        Under(15, 12),
        GoodElse());

    public static readonly ScoreRule TestsWithCode = Rule("testing.tests-with-code", "Code changes that also change tests",
        "The share of commits changing source code that also change a test.", "only when there are test files", "%", SrcTests,
        Under(10, 15, "Change tests together with code", "Nine code changes in ten arrive with no test change."),
        Under(25, 8),
        GoodElse());

    public static readonly ScoreRule SkippedTests = Rule("testing.skipped-tests", "Skipped tests",
        "Tests at HEAD marked to be skipped.", "only when there are test files", "", SrcHeadLines,
        Over(50, 10, "Fix or delete the skipped tests", "A skipped test protects nothing and hides that fact."),
        Over(10, 5));

    public static readonly ScoreRule TestsInCi = Rule("testing.tests-in-ci", "Tests run automatically",
        "Whether any CI system is configured to run them.", $"only with {MinCodeFiles} or more source files", "", SrcCi,
        Exactly(0, 10, "no CI", when: "no CI"));

    // ---- Footprint ----

    public static readonly ScoreRule PackSize = Rule("footprint.pack-size", "Packed history size",
        "Everything git keeps for the repository, every branch, tag and version, as packed in the trace's clone. Read against GitHub's guidance: ideally under 1 GB, and under 5 GB strongly recommended. Only past 5 GB does it take points.",
        AlwaysApplies, " GB", SrcPack,
        Over(RepoStrongGb, 20, "Shrink the repository's history",
            "GitHub strongly recommends staying under 5 GB. Past that, every clone and fetch is slow. Move large files to Git LFS and rewrite them out of history."),
        NoteFrom(RepoIdealGb),
        GoodElse());

    public static readonly ScoreRule HistoryOnlyLargeFiles = Rule("footprint.history-only-large-files", "Large files only in history",
        "The uncompressed size of the blob versions whose path is no longer a file at HEAD, among the 300 largest blob versions of 100 KB or more. Every clone downloads them, compressed, though nothing at HEAD uses them. A path still at HEAD never counts, however many old versions of it there are. Uncompressed, so it overstates what a clone downloads.",
        AlwaysApplies, " MB", SrcBlobs,
        Over(HistoryOnlyHeavyMb, 30),
        Over(HistoryOnlyLargeFilesMb, 15),
        GoodElse());

    public static readonly ScoreRule LargeFilesAtHead = Rule("footprint.large-files-at-head", $"Files at HEAD of {FileWarnMiB} MiB or more",
        $"The largest file in the tree at HEAD, by its size in git. A file kept in Git LFS is a pointer of a few hundred bytes in git, so only files not in LFS can reach these sizes. GitHub warns on a push of a file over {FileWarnMiB} MiB and refuses one over {FileBlockMiB} MiB.",
        AlwaysApplies, " MiB", SrcTree,
        From(FileBlockMiB, 25, $"Move the files of {FileBlockMiB} MiB or more out of git",
            "Hosts refuse or throttle files this large. Track them with Git LFS, or keep them outside the repository.",
            only: "not applicable on GitHub, which refuses the push"),
        From(FileWarnMiB, 10, "Move large files into Git LFS", $"GitHub warns on every push of a file over {FileWarnMiB} MiB, and every clone downloads it in full."),
        GoodElse());

    public static readonly ScoreRule LfsInUse = Rule("footprint.lfs", "Git LFS",
        "Whether .gitattributes sends files to Git LFS. Shown, not scored: LFS pointers are a few hundred bytes and never count as large files.",
        "only when LFS is in use", "", SrcTree,
        new Band(BandTest.Otherwise, 0, 0, "good", "in use"));

    // -----------------------------------------------------------------------------------------------------------------
    //  THE LIST. Every rule above appears here once; a test holds the file to that.
    // -----------------------------------------------------------------------------------------------------------------

    public static readonly IReadOnlyList<ScoreRule> Rules =
    [
        LiveCredentials, PossibleCredentials, BuriedCredentials, BuriedPossibleCredentials, TestCredentials, NoCredentials,
        CredentialFixtures, CredentialFiles, CredentialFilesInHistory, SignedCommits, SecurityPolicy, DependencyBot,

        RevertRate, FixShare, QuickCorrections, ConflictsAtHead, ConflictsInHistory, ContinuousIntegration, CiSuccess,

        GiantCommits, MedianCommitSize, DebtDensity, SilencedWarnings, Rework, LargestFile, HiddenCoupling, JunkFiles,

        SoloProject, BusFactor, TopContributor, OrphanedFiles, ActiveRecently, OneAndDone, Newcomers,

        LastCommit, Trend, UnreleasedWork, Releases, Archived,

        MessageQuality, VagueMessages, Checklist, PullRequests, StaleBranches, ConventionalCommits, AiDeclared,

        TooLittleCode, TestFiles, TestShare, TestsWithCode, SkippedTests, TestsInCi,

        PackSize, HistoryOnlyLargeFiles, LargeFilesAtHead, LfsInUse,
    ];

    public static ScoreRule? Find(string id) => Rules.FirstOrDefault(r => r.Id == id);

    /// <summary>An action or why written for reading, its placeholders named: "Split {file}" → "Split the file".</summary>
    public static string Readable(string text) => text
        .Replace("{file}", "the file", StringComparison.Ordinal)
        .Replace("{person}", "the main author", StringComparison.Ordinal)
        .Replace("{missing}", "the items that are missing", StringComparison.Ordinal);

    /// <summary>
    /// Fills the one placeholder an action or why may carry. With nothing to fill it with, a text that has a
    /// placeholder is left out entirely: "Missing: ." would say less than nothing.
    /// </summary>
    public static string Fill(string text, string? value)
    {
        var open = text.IndexOf('{');
        var close = open < 0 ? -1 : text.IndexOf('}', open);
        if (close < 0) return text;
        return value is null ? "" : string.Concat(text.AsSpan(0, open), value, text.AsSpan(close + 1));
    }

    /// <summary>
    /// Whole percentages that add up to exactly 100, by the largest remainder: each share is floored, and the points
    /// left over go to the largest remainders. Shares that are all 0 give all 0.
    /// </summary>
    public static int[] WholePercents(IReadOnlyList<double> shares)
    {
        var total = shares.Sum();
        if (total <= 0) return new int[shares.Count];
        var exact = shares.Select(s => s / total * 100).ToArray();
        var whole = exact.Select(e => (int)Math.Floor(e)).ToArray();
        var left = 100 - whole.Sum();
        foreach (var i in Enumerable.Range(0, exact.Length).OrderByDescending(i => exact[i] - whole[i]).ThenBy(i => i).Take(left))
            whole[i]++;
        return whole;
    }

    // -----------------------------------------------------------------------------------------------------------------
    //  A WORKED EXAMPLE. A small library of three people, scored live on /method/score and checked by a test.
    // -----------------------------------------------------------------------------------------------------------------

    public static readonly ScoreInputs Example = new()
    {
        OnGitHub = true, Commits = 240, HumanCommits = 220, People = 3, CodeFiles = 40, Kloc = 6, AgeDays = 900,
        CommitsScanned = 240, SignedPct = 10, HasSecurityPolicy = false, HasDependencyBot = false, DependencyManifests = 1,
        RevertPct = 0.8, FixPct = 40, QuickCorrectionPct = 3, CiSystems = ["GitHub Actions"], CiRunsRead = false,
        GiantCommitPct = 3, MedianCommitLines = 80, DebtPerKloc = 4, SuppressionsAtHead = 6, ReworkPct = 30,
        LargestFile = "src/parser.py", LargestFileLines = 1200, CrossModulePairs = 2, JunkFiles = 0,
        BusFactor = 2, BusFactorFirst = "Ada", TopContributorPct = 70, OrphanedPct = 5, Active90 = 2, OneAndDonePct = 0, Newcomers12Months = 1,
        DaysSinceLastCommit = 12, Last6Months = 66, Prev6Months = 60, TrendPct = 10, Tags = 6, DaysSinceLastTag = 40, UnreleasedCommits = 14, MedianDaysBetweenTags = 120,
        MessageScore = 68, VaguePct = 4, ChecklistPct = 70, ChecklistMissing = ["Security policy"], PullRequestPct = 60, StaleBranches = 3, ConventionalPct = 10,
        TestFiles = 12, TestLinePct = 18, CodeCommitsWithTestsPct = 22, SkippedTests = 2,
        PackSizeKb = 12 * 1024, HistoryOnlyBytes = 0, LargeFilesAtHead = 0, LargestFileAtHead = "docs/diagram.png", LargestFileAtHeadBytes = 3 * 1024 * 1024,
    };

    // -----------------------------------------------------------------------------------------------------------------
    //  THE RULE BOOK AS DATA, for /method/score.json.
    // -----------------------------------------------------------------------------------------------------------------

    public sealed record RuleView(string Id, string Dimension, string Label, string Measures, string Applies, string Unit, string Source,
        IReadOnlyList<Band> Bands, IReadOnlyList<string> Reads, int MaxPoints, bool IsCheck, string? Note);

    private static RuleView View(ScoreRule r) =>
        new(r.Id, r.Dimension, r.Label, r.Measures, r.Applies, r.Unit, r.Source, r.Bands,
            r.Bands.Select(b => b.Describe(r.Unit) + (b.Only is null ? "" : $" ({b.Only})") + ": " + b.Effect).ToList(), r.MaxPoints, r.IsCheck, r.Note);

    public static object Document() => new
    {
        Version,
        File,
        Title = "How the ARK score is decided",
        Principles,
        Formula,
        Grades,
        Rounding = "Halves away from zero",
        Tones = new { BadFromPoints, Rule = $"A deduction of {BadFromPoints} points or more is shown as bad, a smaller one as a warning." },
        Priorities = new { FirstPriorityFromPoints, SecondPriorityFromPoints, MaxActions },
        LiveCredentialCap,
        CoverageFloor,
        Coverage,
        Confidence,
        Dimensions,
        Definitions,
        Rules = Rules.Select(View).ToList(),
        PlanHealth = PlanHealthRuleBook.Document(),
        Limitations,
        Changelog,
    };

    public static string Json(JsonSerializerOptions options) => JsonSerializer.Serialize(Document(), options);

    // =================================================================================================================
    //  PART 2. THE RULES, APPLIED. One ScoreInputs in, one ScoreCard out; nothing else is read.
    // =================================================================================================================

    public static ScoreCard Score(ScoreInputs inputs) => new Scoring(inputs).Run();

    /// <summary>
    /// A coverage as a percentage, never rounded onto the floor or onto 100% when it is not there: 0.4951 reads "49.5%",
    /// not "50%", beside a rule that leaves out a dimension below 50%. Otherwise a whole percentage.
    /// </summary>
    public static string CoverageText(double coverage)
    {
        var whole = Round(coverage * 100);
        return coverage < CoverageFloor && whole >= CoverageFloor * 100 || coverage < 1 && whole >= 100
            ? (Math.Floor(coverage * 1000) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : whole.ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// A figure as a factor shows it, from a template that starts with the figure, such as "{0:0.#}%". While the figure,
    /// rounded for display, would sit on or across a band edge the raw value does not, one more decimal is shown: 30.2
    /// under "&gt; 30%" reads "30.2%", not "30%". Any other text is shown as it is.
    /// </summary>
    public static string Show(ScoreRule rule, double value, string template)
    {
        var close = template.IndexOf('}');
        if (!template.StartsWith("{0", StringComparison.Ordinal) || close < 0) return template;
        var spec = template[2..close];
        var format = spec.StartsWith(':') ? spec[1..] : "";
        return string.Concat(Number(rule, value, format), template.AsSpan(close + 1));
    }

    private static string Number(ScoreRule rule, double value, string format)
    {
        var culture = CultureInfo.CurrentCulture;
        var places = Places(format);
        if (places < 0 || !OnEdge(rule, value, places)) return value.ToString(format, culture);
        for (var dp = places + 1; dp < 3; dp++)
            if (!OnEdge(rule, value, dp)) return value.ToString(Extend(format, dp), culture);
        return value.ToString(Extend(format, 3), culture);
    }

    /// <summary>The decimals a fixed-point format shows at most; -1 for a format this cannot extend.</summary>
    private static int Places(string format)
    {
        if (format.Length == 0) return -1;
        if (format[0] is 'N' or 'F') return int.TryParse(format.AsSpan(1), out var n) ? n : -1;
        var section = format.Split(';')[0];
        var dot = section.IndexOf('.');
        return dot < 0 ? 0 : section.Length - dot - 1;
    }

    private static string Extend(string format, int dp)
    {
        if (format[0] is 'N' or 'F') return format[0] + dp.ToString(CultureInfo.InvariantCulture);
        var zeros = "." + new string('0', dp);
        return string.Join(';', format.Split(';').Select(s => (s.IndexOf('.') is var dot and >= 0 ? s[..dot] : s) + zeros));
    }

    private static bool OnEdge(ScoreRule rule, double value, int dp)
    {
        var shown = Round(value, dp);
        foreach (var b in rule.Bands)
            if (b.HasEdge && value != b.At && (shown == b.At || Math.Sign(shown - b.At) != Math.Sign(value - b.At))) return true;
        return false;
    }

    private sealed class Scoring(ScoreInputs x)
    {
        private const double MiB = 1024 * 1024;
        private const long GiBBytes = 1024L * 1024 * 1024;

        private readonly ScoreCard _card = new() { RuleBook = Version, Inputs = x };
        private readonly List<ActionItem> _actions = [];
        private readonly Dictionary<string, Tally> _tally = new(StringComparer.Ordinal);

        /// <summary>What a dimension's rules add up to: the points lost, and the budget that applied and was measured.</summary>
        private sealed class Tally
        {
            public int Lost;
            public double Applicable, Measured;
            public bool Short;
            public int Checks, MeasuredChecks, ShortChecks;
        }

        private Dimension Dim(string key)
        {
            var rule = DimensionOf(key);
            var d = new Dimension { Key = key, Name = rule.Name, Weight = rule.Weight, Score = 100 };
            _card.Dimensions.Add(d);
            _tally[key] = new Tally();
            return d;
        }

        /// <summary>
        /// Applies one rule: the first band the value falls in decides the factor, the points taken and the action filed.
        /// A band with fixed words shows them; one that takes nothing may show the "good" text instead of the figure.
        /// <paramref name="share"/> is the part of the history the value was read over. Returns whether a band matched.
        /// </summary>
        private bool Rate(Dimension d, ScoreRule rule, double value, string text = "{0}", bool only = true, string? fill = null,
            string? good = null, double share = 1, string? reason = null)
        {
            var t = _tally[d.Key];
            if (rule.IsCheck)
            {
                t.Checks++;
                t.MeasuredChecks++;
                t.Applicable += rule.MaxPoints;
                t.Measured += rule.MaxPoints * share;
                if (share < 1) { t.Short = true; t.ShortChecks++; }
            }
            var shown = Show(rule, value, text);
            var band = rule.Pick(value, only);
            if (band is null)
            {
                d.Rules.Add(new RuleOutcome(rule.Id, Measured, 0, shown, null, reason));
                return false;
            }
            var points = band.PointsFor(value);
            var label = band.Label(rule.Unit);
            if (points == 0)
            {
                d.Factors.Add(new Factor(rule.Label, band.Text ?? good ?? shown, 0, band.Tone, rule.Id, label));
                d.Rules.Add(new RuleOutcome(rule.Id, Measured, 0, band.Text ?? good ?? shown, label, reason));
                return true;
            }
            d.Factors.Add(new Factor(rule.Label, band.Text ?? shown, -points, ToneOf(points), rule.Id, label));
            d.Rules.Add(new RuleOutcome(rule.Id, Measured, points, band.Text ?? shown, label, reason));
            t.Lost += points;
            if (band.Action is not null)
                _actions.Add(new ActionItem(PriorityOf(points), d.Name, Fill(band.Action, fill), band.Why is null ? "" : Fill(band.Why, fill)));
            return true;
        }

        /// <summary>A rule whose question does not arise for this repository. It changes nothing.</summary>
        private void Skip(Dimension d, ScoreRule rule, string reason) =>
            d.Rules.Add(new RuleOutcome(rule.Id, NotApplicable, 0, null, null, reason));

        /// <summary>A check that applies but could not be measured: listed with the reason; its budget is not measured.</summary>
        private void Unknown(Dimension d, ScoreRule rule, string reason)
        {
            d.Rules.Add(new RuleOutcome(rule.Id, NotMeasured, 0, null, null, reason));
            if (!rule.IsCheck) return;
            var t = _tally[d.Key];
            t.Checks++;
            t.ShortChecks++;
            t.Applicable += rule.MaxPoints;
            t.Short = true;
            _card.Unmeasured.Add(new UnmeasuredCheck(rule.Id, rule.Label, reason));
        }

        /// <summary>A rule read from the diff scan, which may have stopped before the end of the history.</summary>
        private void Scanned(Dimension d, ScoreRule rule, int count)
        {
            if (!x.SecretScanPartial) { Rate(d, rule, count); return; }
            var share = x.Commits <= 0 ? 0 : Math.Clamp(x.CommitsScanned / (double)x.Commits, 0, 1);
            if (share <= 0) Unknown(d, rule, "the diff scan stopped at its time budget before it read a commit");
            else Rate(d, rule, count, share: share, reason: $"read over {x.CommitsScanned:N0} of {x.Commits:N0} commits: the diff scan stopped at its time budget");
        }

        public ScoreCard Run()
        {
            var solo = x.People <= 1;
            var dormant = x.DaysSinceLastCommit > DormantAfterDays;
            var enoughCode = x.CodeFiles >= MinCodeFiles;
            const string SoloReason = "a solo project";

            // ---- Security ----
            var sec = Dim("security");
            Scanned(sec, LiveCredentials, x.LiveCredentials);
            Scanned(sec, PossibleCredentials, x.LivePossibleCredentials);
            Scanned(sec, BuriedCredentials, x.BuriedCredentials);
            Scanned(sec, BuriedPossibleCredentials, x.BuriedPossibleCredentials);
            Scanned(sec, TestCredentials, x.CredentialsInTests);
            if (x.CredentialsFound == 0) Rate(sec, NoCredentials, 0, x.SecretScanPartial ? "none in the part scanned" : "none");
            else Skip(sec, NoCredentials, "the scan found some");
            Rate(sec, CredentialFixtures, x.CredentialFixtures);
            Rate(sec, CredentialFiles, x.CredentialFilesAtHead);
            Rate(sec, CredentialFilesInHistory, x.CredentialFilesInHistory);
            Rate(sec, SignedCommits, x.SignedPct, "{0:0}%", only: x.Commits >= SigningFromCommits);
            if (solo && !x.HasSecurityPolicy) Skip(sec, SecurityPolicy, SoloReason);
            else Rate(sec, SecurityPolicy, x.HasSecurityPolicy ? 1 : 0, only: !solo);
            if (x.DependencyManifests > 0) Rate(sec, DependencyBot, x.HasDependencyBot ? 1 : 0);
            else Skip(sec, DependencyBot, "no dependency manifests");

            // ---- Reliability ----
            var rel = Dim("reliability");
            Rate(rel, RevertRate, x.RevertPct, "{0:0.#}%");
            Rate(rel, FixShare, x.FixPct, "{0:0}%");
            Rate(rel, QuickCorrections, x.QuickCorrectionPct, "{0:0.#}%");
            Rate(rel, ConflictsAtHead, x.ConflictMarkersAtHead);
            if (x.ConflictMarkersAtHead > 0) Skip(rel, ConflictsInHistory, "conflict markers are left at HEAD, and the rule above speaks for them");
            else Scanned(rel, ConflictsInHistory, x.ConflictMarkerCommits);
            Rate(rel, ContinuousIntegration, x.CiSystems.Count, x.CiSystems.Count == 0 ? "none" : string.Join(", ", x.CiSystems), only: enoughCode);
            if (x.CiSystems.Count == 0) Skip(rel, CiSuccess, "no CI is configured");
            else if (x.CiLentAccess) Skip(rel, CiSuccess, CiLentAccessReason);
            else if (x.CiRunsRead) Rate(rel, CiSuccess, x.CiSuccessPct, "{0:0}%", good: Show(CiSuccess, x.CiSuccessPct, "{0:0}%") + $" of the last {x.CiRuns} runs");
            else Unknown(rel, CiSuccess, string.IsNullOrWhiteSpace(x.CiRunsNote) ? "the host did not report CI runs" : x.CiRunsNote);

            // ---- Maintainability ----
            var mnt = Dim("maintainability");
            Rate(mnt, GiantCommits, x.GiantCommitPct, "{0:0.#}%");
            Rate(mnt, MedianCommitSize, x.MedianCommitLines, "{0:N0} lines");
            Rate(mnt, DebtDensity, x.DebtPerKloc, "{0:0.#} per 1,000 lines", only: x.Kloc > 0);
            Rate(mnt, SilencedWarnings, x.Kloc <= 0 ? 0 : x.SuppressionsAtHead / x.Kloc, "{0:0.#} per 1,000 lines");
            Rate(mnt, Rework, x.ReworkPct, "{0:0}%");
            Rate(mnt, LargestFile, x.LargestFileLines, "{0:N0} lines", fill: x.LargestFile is null ? null : PathClassifier.FileName(x.LargestFile));
            Rate(mnt, HiddenCoupling, x.CrossModulePairs, "{0} pairs");
            Rate(mnt, JunkFiles, x.JunkFiles, "{0:N0}");

            // ---- Team resilience ----
            var team = Dim("resilience");
            if (solo) { Rate(team, SoloProject, 1); Skip(team, BusFactor, "a solo project: the rule above speaks for it"); }
            else { Skip(team, SoloProject, "more than one person"); Rate(team, BusFactor, x.BusFactor, fill: x.BusFactorFirst ?? "the main author"); }
            if (solo) Skip(team, TopContributor, SoloReason);
            else Rate(team, TopContributor, x.TopContributorPct, "{0:0}%");
            Rate(team, OrphanedFiles, x.OrphanedPct, "{0:0}%");
            if (dormant) Skip(team, ActiveRecently, $"dormant: no commit for over {DormantAfterDays} days");
            else Rate(team, ActiveRecently, x.Active90, only: !solo);
            if (x.People >= OneAndDoneFromPeople) Rate(team, OneAndDone, x.OneAndDonePct, "{0:0}%");
            else Skip(team, OneAndDone, $"fewer than {OneAndDoneFromPeople} people");
            Rate(team, Newcomers, x.Newcomers12Months, only: x.AgeDays > NewcomersAfterDays && !solo);

            // ---- Vitality ----
            var vit = Dim("vitality");
            var idle = x.DaysSinceLastCommit;
            Rate(vit, LastCommit, idle, idle > 365 ? $"{ReportBuilder.Humanize(TimeSpan.FromDays(idle))} ago" : idle == 0 ? "today" : $"{idle} days ago");
            if (x.Prev6Months > 0 || x.Last6Months > 0) Rate(vit, Trend, x.TrendPct, "{0:+0;−0}%", only: x.Prev6Months >= TrendFromCommits);
            else Skip(vit, Trend, "no commit in the last year");
            var unreleased = false;
            if (x.DaysSinceLastTag > UnreleasedAfterDays) unreleased = Rate(vit, UnreleasedWork, x.UnreleasedCommits, "{0:N0} commits since the last tag");
            else Skip(vit, UnreleasedWork, x.Tags == 0 ? "no tags" : $"the last tag is {UnreleasedAfterDays} days old or newer");
            if (unreleased) Skip(vit, Releases, "unreleased work speaks for the releases");
            else Rate(vit, Releases, x.Tags, $"{x.Tags:N0} tags" + (x.MedianDaysBetweenTags is { } med ? $", one every {med:0} days" : ""),
                only: x.Commits >= ReleasesFromCommits);
            if (x.Archived) Rate(vit, Archived, 1);
            else Skip(vit, Archived, "not archived");

            // ---- Craft ----
            var craft = Dim("craft");
            if (x.HumanCommits > 0)
            {
                Rate(craft, MessageQuality, x.MessageScore, "{0}/100");
                Rate(craft, VagueMessages, x.VaguePct, "{0:0}%");
            }
            else
            {
                Skip(craft, MessageQuality, "no commits by people");
                Skip(craft, VagueMessages, "no commits by people");
            }
            Rate(craft, Checklist, x.ChecklistPct, "{0}%", fill: x.ChecklistMissing.Count == 0 ? null : string.Join(", ", x.ChecklistMissing));
            Rate(craft, PullRequests, x.PullRequestPct, "{0:0}%",
                only: !solo && x.People >= PullRequestsFromPeople && x.Commits >= PullRequestsFromCommits);
            Rate(craft, StaleBranches, x.StaleBranches);
            Rate(craft, ConventionalCommits, x.ConventionalPct, "{0:0}%");
            // AI use is reported and never scored: the code is judged the same way whoever wrote it.
            if (x.AiCommits > 0) Rate(craft, AiDeclared, x.AiCommitPct, "{0:0.#}%");
            else Skip(craft, AiDeclared, "no commit declares an AI agent");

            // ---- Testing ----
            var test = Dim("testing");
            if (!enoughCode)
            {
                test.Weight = 0;
                Rate(test, TooLittleCode, x.CodeFiles);
                var few = $"fewer than {MinCodeFiles} source files";
                foreach (var rule in (ScoreRule[])[TestFiles, TestShare, TestsWithCode, SkippedTests, TestsInCi]) Skip(test, rule, few);
            }
            else
            {
                Skip(test, TooLittleCode, $"{x.CodeFiles:N0} source files");
                Rate(test, TestFiles, x.TestFiles);
                if (x.TestFiles > 0)
                {
                    Rate(test, TestShare, x.TestLinePct, "{0:0.#}%");
                    Rate(test, TestsWithCode, x.CodeCommitsWithTestsPct, "{0:0}%");
                    Rate(test, SkippedTests, x.SkippedTests, "{0:N0}");
                }
                else
                    foreach (var rule in (ScoreRule[])[TestShare, TestsWithCode, SkippedTests]) Skip(test, rule, "there are no test files");
                Rate(test, TestsInCi, x.CiSystems.Count);
            }

            // ---- Footprint ----
            // Read from the clone alone: what git holds. Never the owner's plan or bill, and never anything an API is asked.
            var foot = Dim("footprint");
            // Shown as Fmt.Bytes writes a size; where that unit is the rule's own, as a template Show can widen, so a
            // figure rounded onto a band edge it is not on gains a decimal (5.004 GB under "> 5 GB", not "5 GB").
            var pack = x.PackSizeKb * 1024;
            Rate(foot, PackSize, x.PackSizeKb / (1024.0 * 1024), pack >= GiBBytes ? "{0:0.##} GB" : Fmt.Bytes(pack));
            Rate(foot, HistoryOnlyLargeFiles, x.HistoryOnlyBytes / MiB, x.HistoryOnlyBytes is >= (long)MiB and < GiBBytes ? "{0:0.#} MB" : Fmt.Bytes(x.HistoryOnlyBytes));
            Rate(foot, LargeFilesAtHead, x.LargestFileAtHeadBytes / MiB,
                x.LargeFilesAtHead == 0 ? "none" : $"{x.LargeFilesAtHead} (largest: {x.LargestFileAtHead}, {Fmt.Bytes(x.LargestFileAtHeadBytes)})",
                only: !x.OnGitHub);
            if (x.UsesLfs) Rate(foot, LfsInUse, 1);
            else Skip(foot, LfsInUse, "Git LFS is not in use");

            return RollUp();
        }

        private ScoreCard RollUp()
        {
            var card = _card;
            var order = Rules.Select((r, i) => (r.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
            foreach (var d in card.Dimensions)
            {
                // Every rule of the dimension leaves exactly one outcome. One the scorer did not reach is said to be so.
                foreach (var rule in Rules.Where(r => r.Dimension == d.Key && d.Rules.All(o => o.Rule != r.Id)))
                    Skip(d, rule, "not reached by the scorer");
                d.Rules = d.Rules.OrderBy(o => order[o.Rule]).ToList();

                var t = _tally[d.Key];
                var coverage = t.Applicable <= 0 ? 1 : t.Measured / t.Applicable;
                var raw = !t.Short ? 100.0 - t.Lost : t.Measured <= 0 ? 100.0 : 100.0 - t.Lost * t.Applicable / t.Measured;
                d.Coverage = Round(coverage, 4);
                d.RawScore = Round(raw, 2);
                d.Score = (int)Round(Math.Clamp(d.RawScore, 0, 100));
                d.Grade = ReportBuilder.GradeOf(d.Score);
                d.NotMeasured = t.Short && coverage < CoverageFloor;
                d.Effective = d.Weight == 0 || d.NotMeasured ? 0 : !t.Short ? d.Weight : Round(d.Weight * coverage, 3);
                var worst = d.Factors.Where(f => f.Points < 0).MinBy(f => f.Points);
                d.Summary = d.NotMeasured ? $"Not measured: only {CoverageText(coverage)} of its points could be read."
                    : worst is null ? "Nothing of concern found." : $"{worst.Label}: {worst.Value}.";
            }
            card.Checks = _tally.Values.Sum(t => t.Checks);
            card.Measured = _tally.Values.Sum(t => t.MeasuredChecks);

            var weight = card.Dimensions.Sum(d => d.Effective);
            foreach (var d in card.Dimensions) d.Share = weight <= 0 ? 0 : Round(d.Effective / weight, 4);
            var exact = weight <= 0 ? 0 : card.Dimensions.Sum(d => Math.Clamp(d.RawScore, 0, 100) * d.Effective) / weight;
            // The whole score is rounded from the two-decimal figure the report shows, so the arithmetic on the page
            // always reproduces it: 84.50 is 85, even where the unrounded mean was 84.495.
            card.RawOverall = Round(exact, 2);
            var overall = (int)Round(card.RawOverall);
            var live = x.LiveCredentials > 0;
            if (live && overall > LiveCredentialCap)   // a live credential outranks everything else
            {
                overall = LiveCredentialCap;
                card.Capped = true;
            }
            card.Overall = overall;
            card.Grade = ReportBuilder.GradeOf(overall);

            var counted = card.Dimensions.Where(d => d.Effective > 0).ToList();
            var best = counted.MaxBy(d => d.Score);
            var weak = counted.MinBy(d => d.Score);
            card.Verdict = (live ? "A credential is live in the code, which caps the grade until it is rotated. " : "") +
                           (best is null || weak is null ? "Too little could be measured to judge the repository."
                           : weak.Score >= 85 ? $"Strong across the board; {best.Name.ToLowerInvariant()} leads at {best.Score}."
                           : $"Strongest in {best.Name.ToLowerInvariant()} ({best.Score}), weakest in {weak.Name.ToLowerInvariant()} ({weak.Score}): {weak.Summary.TrimEnd('.').ToLowerInvariant()}.");

            SetConfidence(card);
            card.Actions = _actions.OrderBy(a => a.Priority).ThenBy(a => card.Dimensions.FindIndex(d => d.Name == a.Dimension)).Take(MaxActions).ToList();
            return card;
        }

        /// <summary>The lower of two readings: how much history there is, and how much of the score rests on checks not measured.</summary>
        private void SetConfidence(ScoreCard card)
        {
            var notes = new List<string>();
            var level = 2;   // 0 low, 1 medium, 2 high
            if (x.Commits < LowConfidenceBelowCommits) { level = 0; notes.Add(ConfidenceRuleFor("few-commits").Note.Replace("{commits}", $"{x.Commits}", StringComparison.Ordinal)); }
            else if (x.Commits < MediumConfidenceBelowCommits) { level = 1; notes.Add(ConfidenceRuleFor("short-history").Note); }

            // The share of the nominal weight the overall score could not rest on measured points: all of a dimension
            // below the floor, and the unmeasured part of one above it.
            var counted = card.Dimensions.Where(d => d.Weight > 0).ToList();
            var nominal = counted.Sum(d => d.Weight);
            var uncovered = nominal <= 0 ? 0 : Math.Max(0, 1 - counted.Sum(d => d.Effective) / nominal);
            var dropped = counted.Where(d => d.NotMeasured).Select(d => d.Name).ToList();
            var shortChecks = _tally.Values.Sum(t => t.ShortChecks);
            if (shortChecks > 0)
            {
                var rule = ConfidenceRuleFor(dropped.Count > 0 || uncovered >= LowConfidenceFromUncovered ? "little-measured" : "not-all-measured");
                level = Math.Min(level, rule.Level == "low" ? 0 : 1);
                var pct = Round(uncovered * 100);
                notes.Add(rule.Note
                    .Replace("{checks}", shortChecks == 1 ? "1 check" : $"{shortChecks} checks", StringComparison.Ordinal)
                    .Replace("{share}", pct < 1 ? "under 1%" : $"{pct:0}%", StringComparison.Ordinal) +
                    (dropped.Count > 0 ? $" Left out of the overall score, as not measured: {string.Join(", ", dropped).ToLowerInvariant()}." : "") +
                    (x.SecretScanPartial ? " The history was too large to read every diff in the time allowed, so the secret scan is partial." : ""));
            }
            if (notes.Count == 0) notes.Add(ConfidenceRuleFor("complete").Note);
            card.Confidence = level switch { 0 => "low", 1 => "medium", _ => "high" };
            card.ConfidenceNote = string.Join(" ", notes);
        }
    }
}
