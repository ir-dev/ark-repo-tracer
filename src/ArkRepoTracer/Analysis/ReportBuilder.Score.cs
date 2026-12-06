using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    /// <summary>
    /// The ARK score. This method only gathers the figures the rules read into <see cref="ScoreInputs"/>; every rule,
    /// threshold and point, and the arithmetic, is in <see cref="ScoreRuleBook"/>, which scores them as a pure function.
    /// The inputs are stored with the report, so anyone can score it again.
    /// </summary>
    private void BuildScore()
    {
        _r.Score = ScoreRuleBook.Score(GatherScoreInputs());

        var s = _r.Security;
        if (s.ScanPartial) _r.Caveats.Add($"The diff scan stopped at its time budget after {s.CommitsScanned:N0} of {_commits.Count:N0} commits; secrets and debt trends cover that part only.");
        if (_head.LinesEstimated) _r.Caveats.Add("The tree is very large: line counts for part of it are estimated from file sizes.");
        if (_h.MergedIdentities > 0) _r.Caveats.Add($"{_h.MergedIdentities:N0} name and e-mail variants were folded into the people they belong to (matching address, GitHub login or full name).");
        if (_r.Ai.Commits > 0 || _r.Ai.Tooling.Count > 0) _r.Caveats.Add("AI contribution is counted from what commits declare (author, trailer, marker). It is a floor: help that leaves no trace in git is not counted.");
        if (_r.Reliability.FutureDatedCommits > 0) _r.Caveats.Add($"{_r.Reliability.FutureDatedCommits} commits carry a date in the future and are left out of recency measures.");
    }

    /// <summary>Every figure a rule reads, from the clone and the host's public facts. Nothing a visitor lent.</summary>
    private ScoreInputs GatherScoreInputs()
    {
        var s = _r.Security;
        var q = _r.Quality;
        var p = _r.People;
        var a = _r.Activity;
        var serious = (SecretFinding f) => f.Severity is "critical" or "high";
        var liveSerious = s.Secrets.Count(f => f.LiveAtHead && !f.InTestPath && serious(f));
        var buriedSerious = s.Secrets.Count(f => !f.LiveAtHead && !f.InTestPath && serious(f));
        var biggest = _r.Code.LargestFiles.FirstOrDefault();
        const long LargeAtHead = ScoreRuleBook.FileWarnMiB * 1024L * 1024;
        var largestAtHead = _head.Files.MaxBy(f => f.Size);

        return new ScoreInputs
        {
            OnGitHub = _in.Repo.Provider is RepoProvider.GitHub or RepoProvider.Gist,
            Commits = _commits.Count,
            HumanCommits = _human.Count,
            People = p.TotalPeople,
            CodeFiles = _head.Files.Count(f => f.Kind == FileKind.Code),
            Kloc = _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test).Sum(f => (long)Math.Max(0, f.Lines)) / 1000.0,
            AgeDays = _r.Overview.AgeDays,

            LiveCredentials = liveSerious,
            LivePossibleCredentials = s.Secrets.Count(f => f.LiveAtHead && !f.InTestPath) - liveSerious,
            BuriedCredentials = buriedSerious,
            BuriedPossibleCredentials = s.Secrets.Count(f => !f.LiveAtHead && !f.InTestPath) - buriedSerious,
            CredentialsInTests = s.Secrets.Count(f => f.InTestPath),
            CredentialsFound = s.Secrets.Count,
            SecretScanPartial = s.ScanPartial,
            CommitsScanned = s.CommitsScanned,
            CredentialFilesAtHead = s.SensitiveFiles.Count(f => f.AtHead && !f.InTestPath),
            CredentialFilesInHistory = s.SensitiveFiles.Count(f => !f.AtHead && !f.InTestPath),
            CredentialFixtures = s.SensitiveFiles.Count(f => f.InTestPath),
            SignedPct = s.SignedPct,
            HasSecurityPolicy = s.HasSecurityPolicy,
            HasDependencyBot = s.HasDependencyBot,
            DependencyManifests = q.Dependencies.Manifests,

            RevertPct = _r.Reliability.RevertPct,
            FixPct = _r.Reliability.FixPct,
            QuickCorrectionPct = _r.Reliability.OopsPct,
            ConflictMarkersAtHead = _r.Reliability.ConflictMarkersAtHead,
            ConflictMarkerCommits = _r.Reliability.ConflictMarkerCommits,
            CiSystems = _r.Reliability.Ci.Systems.ToList(),
            CiRunsRead = _r.Reliability.Ci.RunsAvailable,
            CiRunsNote = _r.Reliability.Ci.RunsAvailable ? null : _r.Reliability.Ci.Unread,
            CiLentAccess = _r.Reliability.Ci.LentAccess,
            CiSuccessPct = _r.Reliability.Ci.SuccessPct,
            CiRuns = _r.Reliability.Ci.Runs,

            GiantCommitPct = q.Sizes.GiantPct,
            MedianCommitLines = q.Sizes.MedianLines,
            DebtPerKloc = q.Debt.PerKloc,
            SuppressionsAtHead = q.Suppressions.AtHead,
            ReworkPct = q.ReworkPct,
            LargestFile = biggest?.Path,
            LargestFileLines = biggest?.Lines ?? 0,
            CrossModulePairs = _r.Code.Coupling.Count(c => c.CrossModule),
            JunkFiles = _r.Hygiene.JunkFiles,

            BusFactor = p.BusFactor.Value,
            BusFactorFirst = p.BusFactor.People.FirstOrDefault(),
            TopContributorPct = p.Top1Pct,
            OrphanedPct = p.BusFactor.OrphanedPct,
            Active90 = p.Active90,
            OneAndDonePct = p.OneAndDonePct,
            Newcomers12Months = p.Newcomers12Months,

            DaysSinceLastCommit = a.DaysSinceLastCommit,
            Last6Months = a.Last6Months,
            Prev6Months = a.Prev6Months,
            TrendPct = a.TrendPct,
            Tags = a.Releases.Tags,
            DaysSinceLastTag = a.Releases.DaysSinceLast,
            UnreleasedCommits = a.Releases.UnreleasedCommits,
            MedianDaysBetweenTags = a.Releases.MedianDaysBetween,
            Archived = _r.Repo.IsArchived,

            MessageScore = q.Messages.AverageScore,
            VaguePct = q.Messages.VaguePct,
            ChecklistPct = _r.Hygiene.ChecklistScore,
            ChecklistMissing = _r.Hygiene.Checklist.Where(c => !c.Present && c.Weight >= 2).Select(c => c.Label).ToList(),
            PullRequestPct = q.PullRequestPct,
            StaleBranches = _r.Hygiene.Branches.Stale,
            ConventionalPct = q.ConventionalPct,
            AiCommits = _r.Ai.Commits,
            AiCommitPct = _r.Ai.CommitPct,

            TestFiles = q.Tests.TestFiles,
            TestLinePct = q.Tests.TestLinePct,
            CodeCommitsWithTestsPct = q.Tests.CodeCommitsWithTestsPct,
            SkippedTests = q.Tests.SkippedAtHead,

            PackSizeKb = _r.Overview.PackSizeKb,
            // By path, not by content: a version counts only when its path is no longer a file at HEAD, so old
            // versions of a file that is still there never count as dead weight.
            HistoryOnlyBytes = _head.BiggestBlobs.Where(b => !_head.ByPath.ContainsKey(b.Path)).Sum(b => b.Size),
            LargeFilesAtHead = _head.Files.Count(f => f.Size >= LargeAtHead),
            LargestFileAtHead = largestAtHead?.Path,
            LargestFileAtHeadBytes = largestAtHead?.Size ?? 0,
            UsesLfs = _head.UsesLfs,
        };
    }

    internal static string GradeOf(int score) => ScoreRuleBook.Grade(score);
}
