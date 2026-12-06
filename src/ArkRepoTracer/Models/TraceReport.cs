namespace ArkRepoTracer.Models;

// The report: everything a trace learned, in the shape the views, the JSON export and the badge read.
// Nothing here ever holds a raw secret or a full e-mail address.

public sealed class TraceReport
{
    /// <summary>The folder this repository's reports live in: <c>github/owner/repo</c>, or <c>private/{key}</c>.</summary>
    public string RepoKey { get; set; } = "";

    /// <summary>When the report was made, as its folder is named: <c>20261205-143015-12345</c> (UTC, to 10 microseconds).</summary>
    public string Stamp { get; set; } = "";

    /// <summary>A fingerprint of every branch and tag the host listed when access was checked. Two traces with the same one read the same history.</summary>
    public string? Refs { get; set; }

    public int SchemaVersion { get; set; } = 3;
    public string EngineVersion { get; set; } = "";
    public DateTimeOffset GeneratedAt { get; set; }
    public double DurationSeconds { get; set; }
    public RepoSummary Repo { get; set; } = new();
    public AccessLedger Access { get; set; } = new();
    public ScoreCard Score { get; set; } = new();
    public Overview Overview { get; set; } = new();
    public Story Story { get; set; } = new();
    public ActivitySection Activity { get; set; } = new();
    public PeopleSection People { get; set; } = new();
    public CodeSection Code { get; set; } = new();
    public QualitySection Quality { get; set; } = new();
    public ReliabilitySection Reliability { get; set; } = new();
    public SecuritySection Security { get; set; } = new();
    public HygieneSection Hygiene { get; set; } = new();
    public AiSection Ai { get; set; } = new();
    public RecommendationSection Recommendations { get; set; } = new();
    public FunSection Fun { get; set; } = new();
    public List<string> Caveats { get; set; } = [];
}

public sealed class RepoSummary
{
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Host { get; set; } = "";
    public string WebUrl { get; set; } = "";
    public string? Description { get; set; }
    public bool IsPrivate { get; set; }
    public string DefaultBranch { get; set; } = "";
    public string HeadSha { get; set; } = "";
    public int? Stars { get; set; }
    public int? Forks { get; set; }
    public int? OpenIssues { get; set; }
    public string? License { get; set; }
    public bool IsFork { get; set; }
    public bool IsArchived { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public List<string> Topics { get; set; } = [];
}

public sealed class AccessLedger
{
    /// <summary>public | token | embedded | device</summary>
    public string Mode { get; set; } = "public";
    public string Summary { get; set; } = "";
    public List<LedgerEvent> Events { get; set; } = [];
}

public sealed record LedgerEvent(DateTimeOffset At, string Text);

// ---------- Score ----------

public sealed class ScoreCard
{
    public int Overall { get; set; }
    public string Grade { get; set; } = "";
    public string Verdict { get; set; } = "";
    public string Confidence { get; set; } = "high";
    public string ConfidenceNote { get; set; } = "";
    public List<Dimension> Dimensions { get; set; } = [];
    public List<ActionItem> Actions { get; set; } = [];

    /// <summary>The version of the rule book (Analysis/ScoreRuleBook.cs) that scored this report. 0: a report from before there was one.</summary>
    public int RuleBook { get; set; }
    /// <summary>The weighted mean before rounding and the cap, to two decimal places.</summary>
    public double RawOverall { get; set; }
    /// <summary>The live-credential cap held the overall score down.</summary>
    public bool Capped { get; set; }
    /// <summary>Checks that applied to this repository, measured or not. Notes and checks that did not apply are not counted.</summary>
    public int Checks { get; set; }
    public int Measured { get; set; }
    /// <summary>Checks that applied but could not be measured. Each took nothing and gave nothing.</summary>
    public List<UnmeasuredCheck> Unmeasured { get; set; } = [];
    /// <summary>Every figure the rules read, as measured, so the report can be scored again. Null in a report from before the rule book.</summary>
    public ScoreInputs? Inputs { get; set; }
}

public sealed class Dimension
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The nominal weight from the rule book; 0 for Testing when there is too little code to judge it.</summary>
    public int Weight { get; set; }
    public int Score { get; set; }
    public string Grade { get; set; } = "";
    public string Summary { get; set; } = "";
    /// <summary>What the report shows: the rules that said something, in the order they were applied.</summary>
    public List<Factor> Factors { get; set; } = [];

    /// <summary>100 minus the points lost, scaled up by the coverage rule when a check was not measured; before clamping, to two decimal places.</summary>
    public double RawScore { get; set; }
    /// <summary>The share of the dimension's point budget that was measured, 0 to 1.</summary>
    public double Coverage { get; set; }
    /// <summary>The weight after the coverage rule: nominal × coverage, or 0 below the coverage floor.</summary>
    public double Effective { get; set; }
    /// <summary>Effective weight over the sum of all effective weights, 0 to 1. 0 in a report from before the rule book.</summary>
    public double Share { get; set; }
    /// <summary>Below the coverage floor: too little was measured to score the dimension at all.</summary>
    public bool NotMeasured { get; set; }
    /// <summary>One outcome for every rule of the dimension, in rule-book order: what each rule read and did.</summary>
    public List<RuleOutcome> Rules { get; set; } = [];
}

/// <param name="Tone">good | warn | bad | neutral</param>
/// <param name="Rule">The id of the rule in the rule book that produced it. Null in a report from before the rule book.</param>
/// <param name="Band">The band the value fell in, e.g. "&gt; 30% → −15". Null in a report from before the rule book.</param>
public sealed record Factor(string Label, string Value, int Points, string Tone, string? Rule = null, string? Band = null);

/// <summary>A check that applied but could not be measured, and why. It moved nothing.</summary>
public sealed record UnmeasuredCheck(string Rule, string Label, string Reason);

/// <summary>What one rule did for one report.</summary>
/// <param name="State">measured | not-applicable | not-measured</param>
/// <param name="Points">Points the rule took, 0 or more.</param>
/// <param name="Value">The value it read, as shown. Null when it read nothing.</param>
/// <param name="Band">The band the value fell in. Null when no band matched or nothing was read.</param>
/// <param name="Reason">Why it did not apply, why it was not measured, or what part of the history it read.</param>
public sealed record RuleOutcome(string Rule, string State, int Points, string? Value, string? Band, string? Reason);

public sealed record ActionItem(int Priority, string Dimension, string Title, string Why);

/// <summary>
/// Every figure a rule of the ARK score reads, as measured from the clone and the host's public facts. Stored with the
/// report, so anyone can score it again with <c>ScoreRuleBook.Score</c>. Nothing here depends on what a visitor lent.
/// </summary>
public sealed record ScoreInputs
{
    // ---- the repository as a whole ----
    /// <summary>The repository is on GitHub, which refuses a push with a file over 100 MiB: a limit the host sets.</summary>
    public bool OnGitHub { get; init; }
    public int Commits { get; init; }
    /// <summary>Non-merge commits by people (bots left out).</summary>
    public int HumanCommits { get; init; }
    /// <summary>People, after folding name and e-mail variants together; bots left out.</summary>
    public int People { get; init; }
    public int CodeFiles { get; init; }
    /// <summary>Lines of source and test code at HEAD, in thousands.</summary>
    public double Kloc { get; init; }
    public int AgeDays { get; init; }

    // ---- security ----
    public int LiveCredentials { get; init; }
    public int LivePossibleCredentials { get; init; }
    public int BuriedCredentials { get; init; }
    public int BuriedPossibleCredentials { get; init; }
    public int CredentialsInTests { get; init; }
    public int CredentialsFound { get; init; }
    public bool SecretScanPartial { get; init; }
    public int CommitsScanned { get; init; }
    public int CredentialFilesAtHead { get; init; }
    public int CredentialFilesInHistory { get; init; }
    public int CredentialFixtures { get; init; }
    public double SignedPct { get; init; }
    public bool HasSecurityPolicy { get; init; }
    public bool HasDependencyBot { get; init; }
    public int DependencyManifests { get; init; }

    // ---- reliability ----
    public double RevertPct { get; init; }
    public double FixPct { get; init; }
    public double QuickCorrectionPct { get; init; }
    public int ConflictMarkersAtHead { get; init; }
    public int ConflictMarkerCommits { get; init; }
    public IReadOnlyList<string> CiSystems { get; init; } = [];
    public bool CiRunsRead { get; init; }
    /// <summary>Why the runs were not read, when they were not: the reason given for "CI success" not being measured.</summary>
    public string? CiRunsNote { get; init; }
    /// <summary>The runs could be asked for only with the access lent for the trace (a private repository): "CI success"
    /// does not apply, whatever that access could read, so the score is the same whoever traces it.</summary>
    public bool CiLentAccess { get; init; }
    public double CiSuccessPct { get; init; }
    public int CiRuns { get; init; }

    // ---- maintainability ----
    public double GiantCommitPct { get; init; }
    public int MedianCommitLines { get; init; }
    public double DebtPerKloc { get; init; }
    public int SuppressionsAtHead { get; init; }
    public double ReworkPct { get; init; }
    public string? LargestFile { get; init; }
    public int LargestFileLines { get; init; }
    public int CrossModulePairs { get; init; }
    public int JunkFiles { get; init; }

    // ---- team resilience ----
    public int BusFactor { get; init; }
    public string? BusFactorFirst { get; init; }
    public double TopContributorPct { get; init; }
    public double OrphanedPct { get; init; }
    public int Active90 { get; init; }
    public double OneAndDonePct { get; init; }
    public int Newcomers12Months { get; init; }

    // ---- vitality ----
    public int DaysSinceLastCommit { get; init; }
    public int Last6Months { get; init; }
    public int Prev6Months { get; init; }
    public double TrendPct { get; init; }
    public int Tags { get; init; }
    public int? DaysSinceLastTag { get; init; }
    public int UnreleasedCommits { get; init; }
    public double? MedianDaysBetweenTags { get; init; }
    public bool Archived { get; init; }

    // ---- craft ----
    public int MessageScore { get; init; }
    public double VaguePct { get; init; }
    public int ChecklistPct { get; init; }
    public IReadOnlyList<string> ChecklistMissing { get; init; } = [];
    public double PullRequestPct { get; init; }
    public int StaleBranches { get; init; }
    public double ConventionalPct { get; init; }
    public int AiCommits { get; init; }
    public double AiCommitPct { get; init; }

    // ---- testing ----
    public int TestFiles { get; init; }
    public double TestLinePct { get; init; }
    public double CodeCommitsWithTestsPct { get; init; }
    public int SkippedTests { get; init; }

    // ---- footprint ----
    /// <summary>The clone's packed size (git count-objects -v, size-pack), in KiB.</summary>
    public long PackSizeKb { get; init; }
    /// <summary>Uncompressed bytes of blob versions whose path is gone from HEAD, among the 300 largest of 100 KB or more.</summary>
    public long HistoryOnlyBytes { get; init; }
    /// <summary>Files at HEAD of 50 MiB or more.</summary>
    public int LargeFilesAtHead { get; init; }
    public string? LargestFileAtHead { get; init; }
    public long LargestFileAtHeadBytes { get; init; }
    public bool UsesLfs { get; init; }
}

// ---------- Overview ----------

public sealed class Overview
{
    public int Commits { get; set; }
    public int CommitsOnDefaultBranch { get; set; }
    public int MergeCommits { get; set; }
    public int Contributors { get; set; }
    public int Bots { get; set; }
    public DateTimeOffset? FirstCommit { get; set; }
    public DateTimeOffset? LastCommit { get; set; }
    public int AgeDays { get; set; }
    public int ActiveDays { get; set; }
    public int Files { get; set; }
    public long Lines { get; set; }
    public long Bytes { get; set; }
    public int Branches { get; set; }
    public int Tags { get; set; }
    public long LinesAdded { get; set; }
    public long LinesDeleted { get; set; }
    public long PackSizeKb { get; set; }
    public int Commits30 { get; set; }
    public int Commits90 { get; set; }
    public int Commits365 { get; set; }
    public int ActivePeople90 { get; set; }
}

// ---------- Story ----------

public sealed class Story
{
    public string Headline { get; set; } = "";
    public List<Era> Eras { get; set; } = [];
    public List<Milestone> Milestones { get; set; } = [];
}

public sealed class Era
{
    public string Name { get; set; } = "";
    /// <summary>launch | surge | steady | quiet | dormant | revival</summary>
    public string Kind { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public int Months { get; set; }
    public int Commits { get; set; }
    public int People { get; set; }
    public List<string> Crew { get; set; } = [];
    public string Theme { get; set; } = "";
    public string Blurb { get; set; } = "";
}

public sealed record Milestone(DateTimeOffset Date, string Kind, string Title, string Detail, string? Sha = null);

// ---------- Activity ----------

public sealed class ActivitySection
{
    public List<MonthPoint> Monthly { get; set; } = [];
    public List<YearPoint> Yearly { get; set; } = [];
    /// <summary>[weekday Mon=0..Sun=6][hour 0..23], in each author's own local time.</summary>
    public int[][] PunchCard { get; set; } = [];
    /// <summary>Daily commit counts for the last 53 weeks, oldest first; the first entry is a Monday.</summary>
    public List<DayPoint> Calendar { get; set; } = [];
    public int LongestStreakDays { get; set; }
    public string? StreakFrom { get; set; }
    public string? StreakTo { get; set; }
    public int LongestGapDays { get; set; }
    public string? GapFrom { get; set; }
    public string? GapTo { get; set; }
    public string? BusiestDay { get; set; }
    public int BusiestDayCommits { get; set; }
    public double WeekendPct { get; set; }
    public double OffHoursPct { get; set; }
    public double CommitsPerActiveDay { get; set; }
    public int Last6Months { get; set; }
    public int Prev6Months { get; set; }
    public double TrendPct { get; set; }
    public int DaysSinceLastCommit { get; set; }
    public List<ZonePoint> TimeZones { get; set; } = [];
    public ReleaseCadence Releases { get; set; } = new();
}

public sealed record MonthPoint(string Month, int Commits, long Added, long Deleted, int Authors);
public sealed record YearPoint(int Year, int Commits, int Authors, long Added, long Deleted);
public sealed record DayPoint(string Date, int Commits);
public sealed record ZonePoint(string Offset, int Commits, int People);

public sealed class ReleaseCadence
{
    public int Tags { get; set; }
    public double SemverPct { get; set; }
    public double? MedianDaysBetween { get; set; }
    public int? DaysSinceLast { get; set; }
    public int UnreleasedCommits { get; set; }
    public List<ReleasePoint> Recent { get; set; } = [];
}

public sealed record ReleasePoint(string Name, DateTimeOffset Date, int? DaysSincePrevious, int? CommitsSincePrevious);

// ---------- People ----------

public sealed class PeopleSection
{
    public List<Contributor> Contributors { get; set; } = [];
    public int TotalPeople { get; set; }
    public int MergedIdentities { get; set; }
    public BusFactor BusFactor { get; set; } = new();
    public double Top1Pct { get; set; }
    public double Top3Pct { get; set; }
    public double Gini { get; set; }
    public List<QuarterPeople> Quarterly { get; set; } = [];
    public double OneAndDonePct { get; set; }
    public int Newcomers12Months { get; set; }
    public int Active90 { get; set; }
    public List<DomainPoint> Domains { get; set; } = [];
    public int CoAuthoredCommits { get; set; }
    public List<PairPoint> Collaboration { get; set; } = [];
    public List<string> BotNames { get; set; } = [];
    public double BotCommitPct { get; set; }
}

public sealed class Contributor
{
    public int Rank { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";      // masked
    public string Domain { get; set; } = "";
    public bool IsBot { get; set; }
    public int Commits { get; set; }
    public double SharePct { get; set; }
    public long Added { get; set; }
    public long Deleted { get; set; }
    public int Files { get; set; }
    public DateTimeOffset First { get; set; }
    public DateTimeOffset Last { get; set; }
    public int ActiveDays { get; set; }
    /// <summary>active | occasional | dormant | departed</summary>
    public string Status { get; set; } = "";
    public int[] Spark { get; set; } = [];        // last 24 months
    public string TopArea { get; set; } = "";
    public string TopLanguage { get; set; } = "";
    public double FixPct { get; set; }
    public int MedianCommitLines { get; set; }
    public int MessageScore { get; set; }
    public double OffHoursPct { get; set; }
    public int Aliases { get; set; }
    public int OwnedFiles { get; set; }
    public string TimeZone { get; set; } = "";
    /// <summary>Commits of theirs that declare an AI agent (a trailer or a marker in the message).</summary>
    public int AiCommits { get; set; }
    public List<string> Badges { get; set; } = [];
}

public sealed class BusFactor
{
    public int Value { get; set; }
    public List<string> People { get; set; } = [];
    public double CoveredPct { get; set; }
    public int FilesConsidered { get; set; }
    public double SingleAuthorPct { get; set; }
    public double OrphanedPct { get; set; }
    public List<OrphanFile> Orphans { get; set; } = [];
}

public sealed record OrphanFile(string Path, int Lines, string Owner, int OwnerIdleDays);
public sealed record QuarterPeople(string Quarter, int Active, int Joined, int Left);
public sealed record DomainPoint(string Domain, int People, int Commits);
public sealed record PairPoint(string A, string B, int SharedFiles);

// ---------- Code ----------

public sealed class CodeSection
{
    public List<LanguagePoint> Languages { get; set; } = [];
    public List<GrowthPoint> Growth { get; set; } = [];
    public List<Hotspot> Hotspots { get; set; } = [];
    public List<CouplingPair> Coupling { get; set; } = [];
    public List<AgeBucket> Age { get; set; } = [];
    public List<FilePoint> LargestFiles { get; set; } = [];
    public List<DirectoryPoint> Directories { get; set; } = [];
    public List<BlobPoint> BiggestBlobs { get; set; } = [];
    public long HistoryBlobBytes { get; set; }
    public long DeadWeightBytes { get; set; }
    public Dictionary<string, int> FilesByKind { get; set; } = [];
    public Dictionary<string, long> LinesByKind { get; set; } = [];
    public double ChurnTop10PctShare { get; set; }
    public bool LinesEstimated { get; set; }
}

public sealed record LanguagePoint(string Name, int Files, long Lines, long Bytes, double Pct);
public sealed record GrowthPoint(string Month, long NetLines, int Files);

public sealed class Hotspot
{
    public string Path { get; set; } = "";
    public int Commits { get; set; }
    public long Churn { get; set; }
    public int Lines { get; set; }
    public int Authors { get; set; }
    public int FixCommits { get; set; }
    public int Complexity { get; set; }
    public string Owner { get; set; } = "";
    public DateTimeOffset LastChanged { get; set; }
    public int Score { get; set; }
}

public sealed record CouplingPair(string A, string B, int Shared, double Degree, bool CrossModule);
public sealed record AgeBucket(string Label, int Files, long Lines);
public sealed record FilePoint(string Path, int Lines, long Bytes);
public sealed record DirectoryPoint(string Path, int Files, long Lines, int Commits, long Churn, int Authors, string Owner, double OwnerPct);
public sealed record BlobPoint(string Path, long Bytes, bool AtHead, int Versions = 1);

// ---------- Quality ----------

public sealed class QualitySection
{
    public List<TypePoint> Taxonomy { get; set; } = [];
    public List<QuarterTypes> TaxonomyQuarterly { get; set; } = [];
    public double ConventionalPct { get; set; }
    public MessageQuality Messages { get; set; } = new();
    public CommitSizes Sizes { get; set; } = new();
    public TestSignals Tests { get; set; } = new();
    public double ReworkPct { get; set; }
    public List<QuarterValue> ReworkQuarterly { get; set; } = [];
    public DebtSignals Debt { get; set; } = new();
    public SuppressionSignals Suppressions { get; set; } = new();
    public double MergeCommitPct { get; set; }
    public double PullRequestPct { get; set; }
    public DependencySignals Dependencies { get; set; } = new();
}

public sealed record TypePoint(string Type, int Commits, double Pct);
public sealed record QuarterTypes(string Quarter, Dictionary<string, int> Counts);
public sealed record QuarterValue(string Quarter, double Value, int Sample);

public sealed class MessageQuality
{
    public int AverageScore { get; set; }
    public int MedianSubjectLength { get; set; }
    public double WithBodyPct { get; set; }
    public double IssueRefPct { get; set; }
    public double VaguePct { get; set; }
    public double OverlongPct { get; set; }
    public List<string> VagueExamples { get; set; } = [];
    public List<BucketPoint> SubjectLengths { get; set; } = [];
    public List<QuarterValue> ScoreQuarterly { get; set; } = [];
}

public sealed record BucketPoint(string Label, int Count);

public sealed class CommitSizes
{
    public int MedianLines { get; set; }
    public int P90Lines { get; set; }
    public double MedianFiles { get; set; }
    public double GiantPct { get; set; }
    public List<BucketPoint> Buckets { get; set; } = [];
    public List<CommitPoint> Giants { get; set; } = [];
}

public sealed record CommitPoint(string Sha, string Subject, string Author, DateTimeOffset Date, int Files, long Lines);

public sealed class TestSignals
{
    public int TestFiles { get; set; }
    public double TestFilePct { get; set; }
    public double TestLinePct { get; set; }
    public double CodeCommitsWithTestsPct { get; set; }
    public List<QuarterValue> Quarterly { get; set; } = [];
    public int SkippedAtHead { get; set; }
    public int SkipsAdded { get; set; }
    public List<FileCount> SkippedFiles { get; set; } = [];
}

public sealed record FileCount(string Path, int Count);

public sealed class DebtSignals
{
    public int Todo { get; set; }
    public int Fixme { get; set; }
    public int Hack { get; set; }
    public int Total { get; set; }
    public double PerKloc { get; set; }
    public int AddedInHistory { get; set; }
    public int RemovedInHistory { get; set; }
    public List<GrowthPoint> Trend { get; set; } = [];
    public List<FileCount> TopFiles { get; set; } = [];
}

public sealed class SuppressionSignals
{
    public int AtHead { get; set; }
    public int AddedInHistory { get; set; }
    public List<BucketPoint> ByKind { get; set; } = [];
    public List<FileCount> TopFiles { get; set; } = [];
    public List<QuarterValue> AddedQuarterly { get; set; } = [];
}

public sealed class DependencySignals
{
    public int Manifests { get; set; }
    public int Lockfiles { get; set; }
    public int UpdateCommits { get; set; }
    public double BotPct { get; set; }
    public int? DaysSinceLastUpdate { get; set; }
    public double UpdatesPerMonth { get; set; }
    public List<string> Ecosystems { get; set; } = [];
}

// ---------- Reliability ----------

public sealed class ReliabilitySection
{
    public int Reverts { get; set; }
    public double RevertPct { get; set; }
    public double? MedianHoursToRevert { get; set; }
    public List<RevertPoint> RevertList { get; set; } = [];
    public double FixPct { get; set; }
    public List<StabilityPoint> Stability { get; set; } = [];
    public int Oops { get; set; }
    public double OopsPct { get; set; }
    public List<CommitPoint> OopsExamples { get; set; } = [];
    public List<FixMagnet> FixMagnets { get; set; } = [];
    public int[] FixesByWeekday { get; set; } = [];
    public int ConflictMarkerCommits { get; set; }
    public List<CommitPoint> ConflictMarkerExamples { get; set; } = [];
    public int ConflictMarkersAtHead { get; set; }
    public CiSignals Ci { get; set; } = new();
    public int FutureDatedCommits { get; set; }
    public int ClockSkewCommits { get; set; }
    public int RewrittenCommits { get; set; }
}

public sealed record RevertPoint(string Sha, string Subject, string Author, DateTimeOffset Date, string? RevertedSha, double? HoursToRevert);
public sealed record StabilityPoint(string Quarter, int Commits, double FixPct, double RevertPct, string Weather);
public sealed record FixMagnet(string Path, int FixCommits, int Commits, double FixPct, int Lines);

public sealed class CiSignals
{
    public List<string> Systems { get; set; } = [];
    public bool RunsAvailable { get; set; }
    public string Note { get; set; } = "";
    /// <summary>Why the runs were not read, in a few words (the host answered with none, did not answer, or the CI is
    /// one the tracer does not read). Shown as the reason the "CI success" rule was not measured.</summary>
    public string? Unread { get; set; }
    /// <summary>The runs were asked for with the access lent for a private repository: shown, never scored. Whether they
    /// can be read depends on that access (another visitor's token may not read them), and the ARK score reads nothing
    /// whose measurability depends on a visitor's credential.</summary>
    public bool LentAccess { get; set; }
    public int Runs { get; set; }
    public double SuccessPct { get; set; }
    public double FailurePct { get; set; }
    public double? MedianMinutes { get; set; }
    /// <summary>Most recent first: success | failure | cancelled | other</summary>
    public List<string> Recent { get; set; } = [];
    public List<WorkflowPoint> Workflows { get; set; } = [];
}

public sealed record WorkflowPoint(string Name, int Runs, double SuccessPct, string Last);

// ---------- Security ----------

public sealed class SecuritySection
{
    public List<SecretFinding> Secrets { get; set; } = [];
    public int SecretsLive { get; set; }
    public int SecretsHistorical { get; set; }
    public int SecretsSuppressed { get; set; }
    public int CommitsScanned { get; set; }
    public long LinesScanned { get; set; }
    public bool ScanPartial { get; set; }
    public List<SensitiveFile> SensitiveFiles { get; set; } = [];
    public double SignedPct { get; set; }
    public List<BucketPoint> SignatureKinds { get; set; } = [];
    public List<QuarterValue> SignedQuarterly { get; set; } = [];
    public bool HasSecurityPolicy { get; set; }
    public bool HasDependencyBot { get; set; }
}

public sealed class SecretFinding
{
    public string Rule { get; set; } = "";
    public string RuleName { get; set; } = "";
    /// <summary>critical | high | medium | low</summary>
    public string Severity { get; set; } = "";
    public string Masked { get; set; } = "";
    /// <summary>An opaque label for the finding (S-001 …). Never derived from the secret.</summary>
    public string Ref { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }
    public string Sha { get; set; } = "";
    public DateTimeOffset Date { get; set; }
    public string Author { get; set; } = "";
    public int Occurrences { get; set; }
    public bool LiveAtHead { get; set; }
    public bool InTestPath { get; set; }
}

public sealed record SensitiveFile(string Path, string Kind, bool AtHead, string Sha, DateTimeOffset Date, string Author, bool InTestPath = false);

// ---------- Hygiene ----------

public sealed class HygieneSection
{
    public List<CheckItem> Checklist { get; set; } = [];
    public int ChecklistScore { get; set; }
    public int JunkFiles { get; set; }
    public List<FileCount> JunkKinds { get; set; } = [];
    public List<string> JunkExamples { get; set; } = [];
    public BranchSignals Branches { get; set; } = new();
    public int Submodules { get; set; }
    public bool UsesLfs { get; set; }
}

public sealed record CheckItem(string Key, string Label, bool Present, string Detail, int Weight, string Why);

public sealed class BranchSignals
{
    public int Total { get; set; }
    public int Merged { get; set; }
    public int Unmerged { get; set; }
    public int Stale { get; set; }
    public List<BranchPoint> Items { get; set; } = [];
}

public sealed record BranchPoint(string Name, DateTimeOffset LastCommit, string Author, bool Merged, int IdleDays);

// ---------- Fun ----------

public sealed class FunSection
{
    public List<Award> Awards { get; set; } = [];
    public int FrustratedCommits { get; set; }
    public int JoyfulCommits { get; set; }
    public List<string> SaltyExamples { get; set; } = [];
    public List<WordPoint> Words { get; set; } = [];
    public List<WordPoint> Emoji { get; set; } = [];
    public List<RecordPoint> Records { get; set; } = [];
    /// <summary>The repo's fingerprint: a compact activity signature the views draw as a glyph.</summary>
    public int[] Fingerprint { get; set; } = [];
}

public sealed record Award(string Title, string Person, string Detail, string Icon);
public sealed record WordPoint(string Word, int Count);
public sealed record RecordPoint(string Label, string Value, string Detail);

// ---------- AI contribution ----------
// Filled by Services/AiContributionService.cs, which is also where every rule and threshold behind it lives.

public sealed class AiSection
{
    public int RuleBookVersion { get; set; }
    /// <summary>none | configured | light | moderate | heavy | dominant</summary>
    public string Level { get; set; } = "none";
    public string Headline { get; set; } = "";
    /// <summary>What the percentages rest on, in one sentence.</summary>
    public string Basis { get; set; } = "";

    /// <summary>Commits that declare an AI agent, out of the commits considered (merges and automation bots left out).</summary>
    public int Commits { get; set; }
    public int CommitsConsidered { get; set; }
    public double CommitPct { get; set; }

    /// <summary>Lines added by those commits, out of all lines added (generated files, lockfiles and binaries left out).</summary>
    public long LinesAdded { get; set; }
    public long LinesConsidered { get; set; }
    public double LinePct { get; set; }

    /// <summary>An estimate of how much of the source code at HEAD came from those commits.</summary>
    public double HeadPct { get; set; }
    public long HeadLines { get; set; }
    public long HeadLinesConsidered { get; set; }

    public int AgentAuthored { get; set; }
    public int CoAuthored { get; set; }
    public int MessageMarked { get; set; }
    /// <summary>Commits an agent authored that sit directly on the default branch with no pull request reference.</summary>
    public int AgentDirectCommits { get; set; }
    public double Last90CommitPct { get; set; }
    public double Last365CommitPct { get; set; }
    public DateTimeOffset? FirstSeen { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public int PeopleUsing { get; set; }
    public int PeopleConsidered { get; set; }
    public int SecretsIntroduced { get; set; }

    public List<AiAgentPoint> Agents { get; set; } = [];
    public List<AiToolingPoint> Tooling { get; set; } = [];
    public bool HasInstructions { get; set; }
    public List<QuarterValue> CommitsQuarterly { get; set; } = [];
    public List<QuarterValue> LinesQuarterly { get; set; } = [];
    public List<AiComparison> Comparison { get; set; } = [];
    public bool ComparisonReliable { get; set; }
    public string ComparisonNote { get; set; } = "";
    public List<AiFilePoint> Files { get; set; } = [];
    public List<AiCommitPoint> Examples { get; set; } = [];
    public List<AiRuleHit> RulesFired { get; set; } = [];
    public List<string> Method { get; set; } = [];
    public List<string> Limits { get; set; } = [];
}

public sealed record AiAgentPoint(string Agent, string Vendor, int Commits, double Pct, long LinesAdded, int Authored, int CoAuthored, int Marked,
    int People, DateTimeOffset First, DateTimeOffset Last, List<string> Variants);

/// <param name="Kind">instructions | settings | workflow | local</param>
public sealed record AiToolingPoint(string Agent, string Path, string Kind, bool AtHead, DateTimeOffset Since, string Rule);

/// <param name="Unit">% | lines | per1000 | score | count</param>
/// <param name="Tone">good | warn | neutral: how the AI-declared commits compare, when the sample allows a comparison</param>
public sealed record AiComparison(string Key, string Check, double Ai, double Others, string Unit, string Tone, string Meaning);

public sealed record AiFilePoint(string Path, int Lines, double AiPct, int AiCommits);
public sealed record AiCommitPoint(string Sha, string Subject, string Author, DateTimeOffset Date, string Agent, string Evidence, string Rule, long Lines);
public sealed record AiRuleHit(string Rule, string Agent, string Signal, string Because, int Commits);

// ---------- Recommendations ----------
// Filled by Services/RecommendationService.cs. Services/FixPromptService.cs turns each one into a prompt for an AI agent.

public sealed class RecommendationSection
{
    public List<Recommendation> Items { get; set; } = [];
    public List<BucketPoint> ByCategory { get; set; } = [];
    public int Now { get; set; }
    public int Next { get; set; }
    public int Later { get; set; }
}

public sealed class Recommendation
{
    /// <summary>A stable key (sec-live-secrets, ci-none …): the same finding has the same key in every report.</summary>
    public string Key { get; set; } = "";
    /// <summary>security | cicd | release | visibility | promotion | testing | quality | team | ai</summary>
    public string Category { get; set; } = "";
    /// <summary>1 now, 2 next, 3 later</summary>
    public int Priority { get; set; }
    /// <summary>S (under an hour) | M (a day) | L (more)</summary>
    public string Effort { get; set; } = "S";
    public string Title { get; set; } = "";
    /// <summary>What the trace found in this repository that makes the recommendation apply.</summary>
    public string Why { get; set; } = "";
    /// <summary>File paths and finding references. Never a secret value.</summary>
    public List<string> Evidence { get; set; } = [];
    /// <summary>What can be done inside a clone of the repository, by an AI agent or by hand.</summary>
    public List<string> Steps { get; set; } = [];
    /// <summary>What needs a person with access outside the clone: rotating a key, a repository setting.</summary>
    public List<string> HumanSteps { get; set; } = [];
    public List<string> DoneWhen { get; set; } = [];
}
