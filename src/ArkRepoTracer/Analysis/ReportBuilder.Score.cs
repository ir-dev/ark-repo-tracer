using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    /// <summary>
    /// The ARK score. Seven dimensions each start at 100 and lose points for what the trace found; every deduction
    /// is listed as a factor, so the number can always be explained. The overall score is their weighted average.
    /// </summary>
    private void BuildScore()
    {
        var card = _r.Score;
        var actions = new List<ActionItem>();
        var codeFiles = _head.Files.Count(f => f.Kind == FileKind.Code);
        var kloc = _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test).Sum(f => (long)Math.Max(0, f.Lines)) / 1000.0;
        var solo = _r.People.TotalPeople <= 1;
        var dormant = _r.Activity.DaysSinceLastCommit > 365;

        Dimension Dim(string key, string name, int weight)
        {
            var d = new Dimension { Key = key, Name = name, Weight = weight, Score = 100 };
            card.Dimensions.Add(d);
            return d;
        }
        void Good(Dimension d, string label, string value) => d.Factors.Add(new Factor(label, value, 0, "good"));
        void Note(Dimension d, string label, string value) => d.Factors.Add(new Factor(label, value, 0, "neutral"));
        void Lose(Dimension d, string label, string value, int points, string? action = null, string? why = null)
        {
            d.Factors.Add(new Factor(label, value, -points, points >= 15 ? "bad" : "warn"));
            d.Score -= points;
            if (action is not null) actions.Add(new ActionItem(points >= 20 ? 1 : points >= 8 ? 2 : 3, d.Name, action, why ?? ""));
        }

        // ---- Security ----
        var sec = Dim("security", "Security", 20);
        var s = _r.Security;
        var liveSerious = s.Secrets.Count(x => x.LiveAtHead && !x.InTestPath && x.Severity is "critical" or "high");
        var liveOther = s.Secrets.Count(x => x.LiveAtHead && !x.InTestPath) - liveSerious;
        var buriedSerious = s.Secrets.Count(x => !x.LiveAtHead && !x.InTestPath && x.Severity is "critical" or "high");
        var buriedOther = s.Secrets.Count(x => !x.LiveAtHead && !x.InTestPath) - buriedSerious;
        var inTests = s.Secrets.Count(x => x.InTestPath);
        if (liveSerious > 0)
            Lose(sec, "Credentials live at HEAD", $"{liveSerious}", Math.Min(60, 30 * liveSerious),
                "Revoke and rotate the credentials that are still in the code", "They are readable by anyone who can read the repository. Rotate first, then remove them and move them to a secret store.");
        if (liveOther > 0)
            Lose(sec, "Possible credentials at HEAD", $"{liveOther}", Math.Min(30, 12 * liveOther),
                "Review the hard-coded values flagged at HEAD", "Each is a password-shaped value assigned in code. Confirm or dismiss them, and move the real ones to configuration.");
        if (buriedSerious > 0)
            Lose(sec, "Credentials buried in history", $"{buriedSerious}", Math.Min(30, 8 * buriedSerious),
                "Rotate credentials that were committed in the past", "Deleting a secret in a later commit does not remove it: every clone still has it. Treat each as leaked.");
        if (buriedOther > 0) Lose(sec, "Possible credentials in history", $"{buriedOther}", Math.Min(12, 3 * buriedOther));
        if (inTests > 0) Lose(sec, "Credential-shaped values in tests and docs", $"{inTests}", Math.Min(5, inTests));
        if (s.Secrets.Count == 0) Good(sec, "Credentials found in any commit", s.ScanPartial ? "none in the part scanned" : "none");
        var sensitiveLive = s.SensitiveFiles.Count(f => f.AtHead && !f.InTestPath);
        var sensitivePast = s.SensitiveFiles.Count(f => !f.AtHead && !f.InTestPath);
        var sensitiveFixtures = s.SensitiveFiles.Count(f => f.InTestPath);
        if (sensitiveFixtures > 0) Note(sec, "Credential-style files among tests and examples", $"{sensitiveFixtures}");
        if (sensitiveLive > 0)
            Lose(sec, "Credential files at HEAD", $"{sensitiveLive}", Math.Min(25, 10 * sensitiveLive),
                "Take credential files out of the repository", "Files such as .env, key files and keystores belong in a secret store, with a pattern in .gitignore.");
        if (sensitivePast > 0) Lose(sec, "Credential files in history", $"{sensitivePast}", Math.Min(10, 3 * sensitivePast));
        if (s.SignedPct >= 80) Good(sec, "Signed commits", $"{s.SignedPct:0}%");
        else if (s.SignedPct < 5 && _commits.Count >= 50) Lose(sec, "Signed commits", $"{s.SignedPct:0}%", 4);
        else Note(sec, "Signed commits", $"{s.SignedPct:0}%");
        if (!s.HasSecurityPolicy && !solo) Lose(sec, "Security policy", "missing", 5, "Add a SECURITY.md", "It tells people how to report a vulnerability without opening a public issue.");
        else if (s.HasSecurityPolicy) Good(sec, "Security policy", "present");
        if (_r.Quality.Dependencies.Manifests > 0)
        {
            if (s.HasDependencyBot) Good(sec, "Dependency update bot", "configured");
            else Lose(sec, "Dependency update bot", "none", 5, "Turn on Dependabot or Renovate", "Known-vulnerable dependencies are the most common way in, and a bot keeps them moving.");
        }

        // ---- Reliability ----
        var rel = Dim("reliability", "Reliability", 15);
        var r = _r.Reliability;
        if (r.RevertPct > 6) Lose(rel, "Revert rate", $"{r.RevertPct:0.#}%", 20, "Find out why so many changes are reverted", "More than one change in sixteen is being backed out. Look at what the reverted commits have in common.");
        else if (r.RevertPct > 3) Lose(rel, "Revert rate", $"{r.RevertPct:0.#}%", 12);
        else if (r.RevertPct > 1) Lose(rel, "Revert rate", $"{r.RevertPct:0.#}%", 5);
        else Good(rel, "Revert rate", $"{r.RevertPct:0.#}%");
        if (r.FixPct > 50) Lose(rel, "Share of commits that are fixes", $"{r.FixPct:0}%", 15, "Shift effort from fixing to preventing", "Over half of the work is repair. The fix magnets below show where a test or a redesign would pay back fastest.");
        else if (r.FixPct > 35) Lose(rel, "Share of commits that are fixes", $"{r.FixPct:0}%", 8);
        else Note(rel, "Share of commits that are fixes", $"{r.FixPct:0}%");
        if (r.OopsPct > 12) Lose(rel, "Quick corrections", $"{r.OopsPct:0.#}%", 10, "Run the build and tests before pushing", "Many commits are immediate corrections of the one before. A pre-commit hook or a draft pull request would catch them.");
        else if (r.OopsPct > 5) Lose(rel, "Quick corrections", $"{r.OopsPct:0.#}%", 5);
        if (r.ConflictMarkersAtHead > 0)
            Lose(rel, "Unresolved merge conflicts at HEAD", $"{r.ConflictMarkersAtHead}", 15, "Resolve the merge conflict markers left in the code", "Conflict markers at HEAD mean a file that is broken right now.");
        else if (r.ConflictMarkerCommits > 0) Lose(rel, "Merge conflicts committed in the past", $"{r.ConflictMarkerCommits}", Math.Min(6, 2 + r.ConflictMarkerCommits));
        if (r.Ci.Systems.Count == 0 && codeFiles >= 3)
            Lose(rel, "Continuous integration", "none", 20, "Set up continuous integration", "Without it, nothing checks that the default branch still builds.");
        else if (r.Ci.RunsAvailable)
        {
            if (r.Ci.SuccessPct < 70) Lose(rel, "CI success rate", $"{r.Ci.SuccessPct:0}%", 15, "Stabilise the pipeline", "A pipeline that fails a third of the time is ignored. Fix or quarantine the flaky jobs.");
            else if (r.Ci.SuccessPct < 85) Lose(rel, "CI success rate", $"{r.Ci.SuccessPct:0}%", 8);
            else Good(rel, "CI success rate", $"{r.Ci.SuccessPct:0}% of the last {r.Ci.Runs} runs");
        }
        else if (r.Ci.Systems.Count > 0) Good(rel, "Continuous integration", string.Join(", ", r.Ci.Systems));

        // ---- Maintainability ----
        var mnt = Dim("maintainability", "Maintainability", 15);
        var q = _r.Quality;
        if (q.Sizes.GiantPct > 15) Lose(mnt, "Giant commits", $"{q.Sizes.GiantPct:0.#}%", 12, "Break work into smaller commits", "Very large commits cannot be reviewed or bisected.");
        else if (q.Sizes.GiantPct > 5) Lose(mnt, "Giant commits", $"{q.Sizes.GiantPct:0.#}%", 6);
        else Good(mnt, "Giant commits", $"{q.Sizes.GiantPct:0.#}%");
        if (q.Sizes.MedianLines > 200) Lose(mnt, "Median commit size", $"{q.Sizes.MedianLines:N0} lines", 6);
        else Note(mnt, "Median commit size", $"{q.Sizes.MedianLines:N0} lines");
        if (q.Debt.PerKloc > 15) Lose(mnt, "TODO / FIXME / HACK density", $"{q.Debt.PerKloc:0.#} per 1,000 lines", 10, "Burn down the oldest TODO and FIXME markers", "They are debt nobody has scheduled.");
        else if (q.Debt.PerKloc > 5) Lose(mnt, "TODO / FIXME / HACK density", $"{q.Debt.PerKloc:0.#} per 1,000 lines", 5);
        else if (kloc > 0) Good(mnt, "TODO / FIXME / HACK density", $"{q.Debt.PerKloc:0.#} per 1,000 lines");
        var supPerKloc = kloc <= 0 ? 0 : q.Suppressions.AtHead / kloc;
        if (supPerKloc > 10) Lose(mnt, "Silenced warnings", $"{supPerKloc:0.#} per 1,000 lines", 10, "Fix the warnings that are being silenced", "Each suppression is a warning someone chose not to hear.");
        else if (supPerKloc > 3) Lose(mnt, "Silenced warnings", $"{supPerKloc:0.#} per 1,000 lines", 5);
        if (q.ReworkPct > 40) Lose(mnt, "Rework within three weeks", $"{q.ReworkPct:0}%", 10);
        else if (q.ReworkPct > 25) Lose(mnt, "Rework within three weeks", $"{q.ReworkPct:0}%", 5);
        else Note(mnt, "Rework within three weeks", $"{q.ReworkPct:0}%");
        var biggest = _r.Code.LargestFiles.FirstOrDefault();
        if (biggest is { Lines: > 3000 })
            Lose(mnt, "Largest source file", $"{biggest.Lines:N0} lines", 5, $"Split {PathClassifier.FileName(biggest.Path)}", "A file this large is hard to hold in one head, and usually a hotspot.");
        var cross = _r.Code.Coupling.Count(c => c.CrossModule);
        if (cross >= 10) Lose(mnt, "Hidden coupling across modules", $"{cross} pairs", 8, "Untangle the modules that always change together", "Files in different modules that change in the same commit share a concept the design does not name.");
        else if (cross >= 5) Lose(mnt, "Hidden coupling across modules", $"{cross} pairs", 5);
        if (_r.Hygiene.JunkFiles > 50) Lose(mnt, "Files that should be ignored", $"{_r.Hygiene.JunkFiles:N0}", 8, "Remove build output and local files, and ignore them", "They bloat every clone and cause meaningless diffs.");
        else if (_r.Hygiene.JunkFiles > 0) Lose(mnt, "Files that should be ignored", $"{_r.Hygiene.JunkFiles:N0}", 3);
        if (_r.Code.DeadWeightBytes > 50L * 1024 * 1024)
            Lose(mnt, "Large files only in history", $"{_r.Code.DeadWeightBytes / (1024 * 1024):N0} MB", 5);

        // ---- Team resilience ----
        var team = Dim("resilience", "Team resilience", 15);
        var p = _r.People;
        var bus = p.BusFactor.Value;
        if (solo) Lose(team, "Bus factor", "1 (a solo project)", 25);
        else if (bus <= 1)
            Lose(team, "Bus factor", "1", 35, "Spread knowledge of the code beyond one person",
                $"If {p.BusFactor.People.FirstOrDefault() ?? "the main author"} left, most files would have nobody who knows them. Pair on reviews and rotate ownership.");
        else if (bus == 2) Lose(team, "Bus factor", "2", 18, "Grow a third maintainer", "Two people hold the knowledge of most of the code.");
        else if (bus == 3) Lose(team, "Bus factor", "3", 8);
        else Good(team, "Bus factor", $"{bus}");
        if (!solo)
        {
            if (p.Top1Pct > 80) Lose(team, "Commits by the top contributor", $"{p.Top1Pct:0}%", 10);
            else if (p.Top1Pct > 60) Lose(team, "Commits by the top contributor", $"{p.Top1Pct:0}%", 5);
            else Note(team, "Commits by the top contributor", $"{p.Top1Pct:0}%");
        }
        if (p.BusFactor.OrphanedPct > 30)
            Lose(team, "Files whose authors have gone", $"{p.BusFactor.OrphanedPct:0}%", 15, "Adopt the orphaned code", "Nobody who wrote these files has committed in over a year. Assign owners before they need changing in a hurry.");
        else if (p.BusFactor.OrphanedPct > 10) Lose(team, "Files whose authors have gone", $"{p.BusFactor.OrphanedPct:0}%", 7);
        if (!dormant)
        {
            if (p.Active90 == 0) Lose(team, "People active in the last 90 days", "0", 15);
            else if (p.Active90 == 1 && !solo) Lose(team, "People active in the last 90 days", "1", 8);
            else Note(team, "People active in the last 90 days", $"{p.Active90}");
        }
        if (p.TotalPeople >= 10) Note(team, "Contributors with a single commit", $"{p.OneAndDonePct:0}%");
        if (p.Newcomers12Months > 0) Good(team, "New contributors in the last year", $"{p.Newcomers12Months}");
        else if (_r.Overview.AgeDays > 730 && !solo) Lose(team, "New contributors in the last year", "0", 5);

        // ---- Vitality ----
        var vit = Dim("vitality", "Vitality", 10);
        var a = _r.Activity;
        var idle = a.DaysSinceLastCommit;
        if (idle > 730) Lose(vit, "Last commit", $"{Humanize(TimeSpan.FromDays(idle))} ago", 60);
        else if (idle > 365) Lose(vit, "Last commit", $"{Humanize(TimeSpan.FromDays(idle))} ago", 45);
        else if (idle > 180) Lose(vit, "Last commit", $"{idle} days ago", 30);
        else if (idle > 90) Lose(vit, "Last commit", $"{idle} days ago", 15);
        else if (idle > 30) Lose(vit, "Last commit", $"{idle} days ago", 5);
        else Good(vit, "Last commit", idle == 0 ? "today" : $"{idle} days ago");
        if (a.Prev6Months >= 10 && a.TrendPct <= -50) Lose(vit, "Activity, last six months against the six before", $"{a.TrendPct:+0;−0}%", 10);
        else if (a.Prev6Months > 0 || a.Last6Months > 0) Note(vit, "Activity, last six months against the six before", $"{a.TrendPct:+0;−0}%");
        if (a.Releases.Tags == 0 && _commits.Count >= 200)
            Lose(vit, "Releases", "no tags", 5, "Tag releases", "Tags tell users which commit is safe to depend on, and make a changelog possible.");
        else if (a.Releases is { DaysSinceLast: > 365, UnreleasedCommits: > 20 })
            Lose(vit, "Unreleased work", $"{a.Releases.UnreleasedCommits:N0} commits since the last tag", 8, "Cut a release", "There is over a year of work on the default branch that no release contains.");
        else if (a.Releases.Tags > 0) Good(vit, "Releases", $"{a.Releases.Tags:N0} tags" + (a.Releases.MedianDaysBetween is { } med ? $", one every {med:0} days" : ""));
        if (_r.Repo.IsArchived) Note(vit, "Archived", "the owner has marked this repository read-only");

        // ---- Craft ----
        var craft = Dim("craft", "Craft", 10);
        var m = q.Messages;
        if (_human.Count > 0)
        {
            if (m.AverageScore < 50) Lose(craft, "Commit message quality", $"{m.AverageScore}/100", 20, "Write commit messages that say why", "Most messages here would not help someone reading the log in a year.");
            else if (m.AverageScore < 65) Lose(craft, "Commit message quality", $"{m.AverageScore}/100", 10);
            else if (m.AverageScore < 75) Lose(craft, "Commit message quality", $"{m.AverageScore}/100", 4);
            else Good(craft, "Commit message quality", $"{m.AverageScore}/100");
            if (m.VaguePct > 15) Lose(craft, "Vague messages (“fix”, “update”, “wip”)", $"{m.VaguePct:0}%", 8);
            else if (m.VaguePct > 5) Lose(craft, "Vague messages (“fix”, “update”, “wip”)", $"{m.VaguePct:0}%", 4);
        }
        var check = _r.Hygiene.ChecklistScore;
        var missing = _r.Hygiene.Checklist.Where(c => !c.Present && c.Weight >= 2).Select(c => c.Label).ToList();
        var missingWhy = missing.Count == 0 ? null : "Missing: " + string.Join(", ", missing) + ".";
        if (check < 40) Lose(craft, "Repository checklist", $"{check}%", 20, "Add the basics a repository is expected to have", missingWhy);
        else if (check < 60) Lose(craft, "Repository checklist", $"{check}%", 12, "Complete the repository checklist", missingWhy);
        else if (check < 80) Lose(craft, "Repository checklist", $"{check}%", 5);
        else Good(craft, "Repository checklist", $"{check}%");
        if (!solo && p.TotalPeople >= 3 && q.PullRequestPct < 20 && _commits.Count >= 50)
            Lose(craft, "Changes landing through pull requests", $"{q.PullRequestPct:0}%", 8, "Land changes through pull requests", "Most commits reach the default branch without a review trail.");
        else if (q.PullRequestPct >= 50) Good(craft, "Changes landing through pull requests", $"{q.PullRequestPct:0}%");
        if (_r.Hygiene.Branches.Stale > 20) Lose(craft, "Stale branches", $"{_r.Hygiene.Branches.Stale}", 4, "Delete merged and abandoned branches", "They hide the branches that matter.");
        if (q.ConventionalPct >= 60) Good(craft, "Conventional Commits", $"{q.ConventionalPct:0}%");
        // AI use is reported and never scored: the code is judged the same way whoever wrote it.
        if (_r.Ai.Commits > 0) Note(craft, "Commits that declare an AI agent (not scored)", $"{_r.Ai.CommitPct:0.#}%");

        // ---- Testing ----
        var test = Dim("testing", "Testing", 15);
        var t = q.Tests;
        if (codeFiles < 3)
        {
            test.Weight = 0;
            Note(test, "Source code", "too little to judge testing");
        }
        else
        {
            if (t.TestFiles == 0)
                Lose(test, "Test files", "none", 60, "Start a test suite", "There is not one test file. Begin with the fix magnets: the files that break most.");
            else
            {
                if (t.TestLinePct < 5) Lose(test, "Share of code that is tests", $"{t.TestLinePct:0.#}%", 25, "Grow the test suite", "Tests are a sliver of the code base.");
                else if (t.TestLinePct < 15) Lose(test, "Share of code that is tests", $"{t.TestLinePct:0.#}%", 12);
                else Good(test, "Share of code that is tests", $"{t.TestLinePct:0.#}%");
                if (t.CodeCommitsWithTestsPct < 10) Lose(test, "Code changes that also change tests", $"{t.CodeCommitsWithTestsPct:0}%", 15, "Change tests together with code", "Nine code changes in ten arrive with no test change.");
                else if (t.CodeCommitsWithTestsPct < 25) Lose(test, "Code changes that also change tests", $"{t.CodeCommitsWithTestsPct:0}%", 8);
                else Good(test, "Code changes that also change tests", $"{t.CodeCommitsWithTestsPct:0}%");
                if (t.SkippedAtHead > 50) Lose(test, "Skipped tests", $"{t.SkippedAtHead:N0}", 10, "Fix or delete the skipped tests", "A skipped test protects nothing and hides that fact.");
                else if (t.SkippedAtHead > 10) Lose(test, "Skipped tests", $"{t.SkippedAtHead:N0}", 5);
            }
            if (r.Ci.Systems.Count == 0) Lose(test, "Tests run automatically", "no CI", 10);
        }

        // ---- roll up ----
        foreach (var d in card.Dimensions)
        {
            d.Score = Math.Clamp(d.Score, 0, 100);
            d.Grade = GradeOf(d.Score);
            var worst = d.Factors.Where(f => f.Points < 0).MinBy(f => f.Points);
            d.Summary = worst is null ? "Nothing of concern found." : $"{worst.Label}: {worst.Value}.";
        }
        var weight = card.Dimensions.Sum(d => d.Weight);
        var overall = weight == 0 ? 0 : (int)Math.Round(card.Dimensions.Sum(d => d.Score * (double)d.Weight) / weight);
        if (liveSerious > 0 && overall > 69) overall = 69;   // a live credential outranks everything else
        card.Overall = overall;
        card.Grade = GradeOf(overall);

        var counted = card.Dimensions.Where(d => d.Weight > 0).ToList();
        var best = counted.MaxBy(d => d.Score)!;
        var weak = counted.MinBy(d => d.Score)!;
        card.Verdict = (liveSerious > 0 ? "A credential is live in the code, which caps the grade until it is rotated. " : "") +
                       (weak.Score >= 85
                           ? $"Strong across the board; {best.Name.ToLowerInvariant()} leads at {best.Score}."
                           : $"Strongest in {best.Name.ToLowerInvariant()} ({best.Score}), weakest in {weak.Name.ToLowerInvariant()} ({weak.Score}): {weak.Summary.TrimEnd('.').ToLowerInvariant()}.");

        (card.Confidence, card.ConfidenceNote) = _commits.Count switch
        {
            < 30 => ("low", $"Only {_commits.Count} commits: too little history for the score to mean much yet."),
            < 150 => ("medium", "A short history: trends and ratios are based on a small sample."),
            _ when s.ScanPartial => ("medium", "The history was too large to read every diff in the time allowed, so the secret scan is partial."),
            _ => ("high", "Based on the complete history."),
        };

        card.Actions = actions.OrderBy(x => x.Priority).ThenBy(x => card.Dimensions.FindIndex(d => d.Name == x.Dimension)).Take(8).ToList();

        if (s.ScanPartial) _r.Caveats.Add($"The diff scan stopped at its time budget after {s.CommitsScanned:N0} of {_commits.Count:N0} commits; secrets and debt trends cover that part only.");
        if (_head.LinesEstimated) _r.Caveats.Add("The tree is very large: line counts for part of it are estimated from file sizes.");
        if (_h.MergedIdentities > 0) _r.Caveats.Add($"{_h.MergedIdentities:N0} name and e-mail variants were folded into the people they belong to (matching address, GitHub login or full name).");
        if (_r.Ai.Commits > 0 || _r.Ai.Tooling.Count > 0) _r.Caveats.Add("AI contribution is counted from what commits declare (author, trailer, marker). It is a floor: help that leaves no trace in git is not counted.");
        if (_r.Reliability.FutureDatedCommits > 0) _r.Caveats.Add($"{_r.Reliability.FutureDatedCommits} commits carry a date in the future and are left out of recency measures.");
    }

    internal static string GradeOf(int score) => score switch
    {
        >= 93 => "A+", >= 85 => "A", >= 75 => "B", >= 62 => "C", >= 48 => "D", _ => "F",
    };
}
