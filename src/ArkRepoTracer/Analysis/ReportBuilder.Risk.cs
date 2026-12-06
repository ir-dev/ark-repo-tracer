using System.Text.RegularExpressions;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    // ---------- reliability ----------

    private void BuildReliability()
    {
        var rel = _r.Reliability;
        var quarters = QuartersBetween(_first, _last, 24).ToList();

        // Reverts, and how long the reverted change lived.
        var reverts = _work.Where(c => c.Type == "revert").ToList();
        rel.Reverts = reverts.Count;
        rel.RevertPct = Pct(reverts.Count, _work.Count);
        var hours = new List<double>();
        var list = new List<RevertPoint>();
        foreach (var c in reverts)
        {
            CommitInfo? original = null;
            if (c.RevertsSha is { } sha)
                original = sha.Length == 40 ? _h.BySha.GetValueOrDefault(sha) : _commits.FirstOrDefault(o => o.Sha.StartsWith(sha, StringComparison.Ordinal));
            double? lived = original is null ? null : Math.Max(0, (c.AuthorDate - original.AuthorDate).TotalHours);
            if (lived is { } h) hours.Add(h);
            list.Add(new RevertPoint(c.Short, Clip(c.Subject, 110), c.Who.Name, c.AuthorDate, original?.Short, lived is null ? null : Math.Round(lived.Value, 1)));
        }
        rel.RevertList = list.OrderByDescending(r => r.Date).Take(12).ToList();
        rel.MedianHoursToRevert = hours.Count == 0 ? null : Math.Round(Median(hours), 1);

        rel.FixPct = Pct(_work.Count(c => c.Type == "fix"), _work.Count);

        // The stability timeline: each quarter's share of fixes and reverts, read as weather.
        var byQuarter = _work.GroupBy(c => Quarter(c.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var q in quarters)
        {
            if (!byQuarter.TryGetValue(q, out var commits)) { rel.Stability.Add(new StabilityPoint(q, 0, 0, 0, "still")); continue; }
            var fix = Pct(commits.Count(c => c.Type == "fix"), commits.Count);
            var rev = Pct(commits.Count(c => c.Type == "revert"), commits.Count);
            var weather = commits.Count < 5 ? "still" : rev >= 5 || fix >= 50 ? "storm" : fix >= 35 ? "rough" : fix >= 20 ? "breeze" : "calm";
            rel.Stability.Add(new StabilityPoint(q, commits.Count, fix, rev, weather));
        }

        // "Oops" commits: a quick follow-up by the same person on the same files, that reads like a correction.
        var lastBy = new Dictionary<Identity, CommitInfo>();
        var oops = new List<CommitInfo>();
        foreach (var c in _human)
        {
            if (lastBy.TryGetValue(c.Who, out var prev) && (c.AuthorDate - prev.AuthorDate).TotalMinutes is >= 0 and <= 30 &&
                (c.Type == "fix" || c.Vague || OopsWords().IsMatch(c.Subject)) &&
                c.Files.Length is > 0 and <= 200 && prev.Files.Length <= 200 && c.Files.Any(f => prev.Files.Any(p => p.Path == f.Path)))
                oops.Add(c);
            lastBy[c.Who] = c;
        }
        rel.Oops = oops.Count;
        rel.OopsPct = Pct(oops.Count, _human.Count);
        rel.OopsExamples = oops.OrderByDescending(c => c.AuthorDate).Take(6).Select(Point).ToList();

        rel.FixMagnets = _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test or FileKind.Config)
            .Select(f => (File: f, Stat: _files.GetValueOrDefault(f.Path)))
            .Where(x => x.Stat is { FixCommits: >= 3 })
            .OrderByDescending(x => x.Stat!.FixCommits).Take(12)
            .Select(x => new FixMagnet(x.File.Path, x.Stat!.FixCommits, x.Stat.Commits, Pct(x.Stat.FixCommits, x.Stat.Commits), Math.Max(0, x.File.Lines))).ToList();

        rel.FixesByWeekday = new int[7];
        foreach (var c in _human.Where(c => c.Type == "fix")) rel.FixesByWeekday[Weekday(c.AuthorDate)]++;

        var conflicted = _in.Patches.PerCommit.Where(kv => kv.Value.ConflictMarkers && _h.BySha.ContainsKey(kv.Key)).Select(kv => _h.BySha[kv.Key]).ToList();
        rel.ConflictMarkerCommits = conflicted.Count;
        rel.ConflictMarkerExamples = conflicted.OrderByDescending(c => c.AuthorDate).Take(5).Select(Point).ToList();
        rel.ConflictMarkersAtHead = _head.Files.Sum(f => f.ConflictMarkers);

        rel.Ci = _in.Ci ?? new CiSignals();
        rel.Ci.Systems = _head.Files.Select(f => PathClassifier.CiSystem(f.Path)).Where(s => s is not null).Select(s => s!).Distinct().OrderBy(s => s).ToList();
        if (!rel.Ci.RunsAvailable)
        {
            if (rel.Ci.Systems.Count == 0)
            {
                rel.Ci.Note = "No CI configuration was found in the repository.";
                rel.Ci.Unread = null;
            }
            else
            {
                rel.Ci.Unread = CiUnread(_in.Repo.Provider, rel.Ci.Systems, rel.Ci.Unread);
                rel.Ci.Note = $"CI is configured ({string.Join(", ", rel.Ci.Systems)}), but its run results were not read: {rel.Ci.Unread}.";
            }
        }

        rel.FutureDatedCommits = _commits.Count(c => c.AuthorDate > _now.AddDays(1));
        rel.RewrittenCommits = _work.Count(c => Math.Abs((c.CommitDate - c.AuthorDate).TotalDays) > 1);
        rel.ClockSkewCommits = _commits.Count(c => c.Parents.Any(p => _h.BySha.TryGetValue(p, out var parent) && parent.CommitDate > c.CommitDate.AddHours(1)));
    }

    /// <summary>
    /// Why CI runs were not read, in a few words, most specific first: the host is one whose runs are not read, the
    /// repository's CI is not the host's own, the host answered with no runs, or the host did not answer at all.
    /// </summary>
    internal static string CiUnread(RepoProvider provider, IReadOnlyCollection<string> systems, string? answered)
    {
        var (host, own) = provider switch
        {
            RepoProvider.GitHub => ("GitHub", "GitHub Actions"),
            RepoProvider.GitLab => ("GitLab", "GitLab CI"),
            _ => ((string?)null, (string?)null),
        };
        if (host is null) return "runs are read only for repositories on GitHub and GitLab";
        if (!systems.Contains(own!)) return $"runs are read only from {own}, and this repository's CI is {string.Join(", ", systems)}";
        return string.IsNullOrWhiteSpace(answered) ? $"{host} did not answer when asked for the runs" : answered;
    }

    [GeneratedRegex(@"\b(oops|whoops|typo|forgot|forgotten|missed|again|really|actually|for real|this time|try(ing)? again|fix (the )?(build|ci|lint|tests?|compile|compilation|import|imports|pipeline))\b", RegexOptions.IgnoreCase)]
    private static partial Regex OopsWords();

    // ---------- security ----------

    private static readonly string[] SeverityOrder = ["critical", "high", "medium", "low"];

    private void BuildSecurity()
    {
        var sec = _r.Security;
        var n = 0;
        foreach (var raw in _in.Patches.Secrets)
        {
            if (!_h.BySha.TryGetValue(raw.Sha, out var commit)) continue;
            var inTest = PathClassifier.IsFixturePath(raw.File);
            var severity = raw.Rule.Severity;
            if (inTest) severity = SeverityOrder[Math.Min(3, Array.IndexOf(SeverityOrder, severity) + (raw.Rule.Generic ? 2 : 1))];
            sec.Secrets.Add(new SecretFinding
            {
                Rule = raw.Rule.Id,
                RuleName = raw.Rule.Name,
                Severity = severity,
                Masked = SecretScanner.Mask(raw.Rule, raw.Value),
                File = raw.File,
                Line = raw.Line,
                Sha = commit.Short,
                Date = commit.AuthorDate,
                Author = commit.Who.Name,
                Occurrences = raw.Occurrences,
                LiveAtHead = _head.LiveNeedles.Contains(raw.Value),
                InTestPath = inTest,
            });
        }
        sec.Secrets = sec.Secrets.OrderByDescending(s => s.LiveAtHead).ThenBy(s => Array.IndexOf(SeverityOrder, s.Severity)).ThenByDescending(s => s.Date).ToList();
        sec.SecretsLive = sec.Secrets.Count(s => s.LiveAtHead);
        sec.SecretsHistorical = sec.Secrets.Count - sec.SecretsLive;
        sec.SecretsSuppressed = _in.Patches.SecretsSuppressed + Math.Max(0, sec.Secrets.Count - 200);
        if (sec.Secrets.Count > 200) sec.Secrets = sec.Secrets.Take(200).ToList();
        foreach (var s in sec.Secrets) s.Ref = $"S-{++n:000}";
        sec.CommitsScanned = _in.Patches.CommitsScanned;
        sec.LinesScanned = _in.Patches.LinesScanned;
        sec.ScanPartial = _in.Patches.Partial;

        // Files that are credentials by their nature, whenever they entered history.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in _work)
            foreach (var f in c.Files)
            {
                if (seen.Contains(f.Path) || PathClassifier.SensitiveKind(f.Path) is not { } kind || PathClassifier.IsGenerated(f.Path)) continue;
                seen.Add(f.Path);
                sec.SensitiveFiles.Add(new SensitiveFile(f.Path, kind, _head.ByPath.ContainsKey(f.Path), c.Short, c.AuthorDate, c.Who.Name, PathClassifier.IsFixturePath(f.Path)));
            }
        sec.SensitiveFiles = sec.SensitiveFiles.OrderBy(f => f.InTestPath).ThenByDescending(f => f.AtHead).ThenByDescending(f => f.Date).Take(40).ToList();

        sec.SignedPct = Pct(_commits.Count(c => c.Signature != 'N'), _commits.Count);
        sec.SignatureKinds = _commits.Where(c => c.Signature != 'N').GroupBy(c => c.Signature)
            .Select(g => new BucketPoint(g.Key switch { 'S' => "SSH", 'X' => "X.509", _ => "GPG" }, g.Count())).OrderByDescending(b => b.Count).ToList();
        var byQuarter = _commits.GroupBy(c => Quarter(c.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
        sec.SignedQuarterly = QuartersBetween(_first, _last, 24).Where(byQuarter.ContainsKey)
            .Select(k => new QuarterValue(k, Pct(byQuarter[k].Count(c => c.Signature != 'N'), byQuarter[k].Count), byQuarter[k].Count)).ToList();

        sec.HasSecurityPolicy = HasAny("SECURITY.md", ".github/SECURITY.md", "docs/SECURITY.md", "SECURITY.rst", "SECURITY.txt", "SECURITY");
        sec.HasDependencyBot = HasAny(".github/dependabot.yml", ".github/dependabot.yaml", "renovate.json", "renovate.json5", ".renovaterc",
            ".renovaterc.json", ".github/renovate.json", ".github/renovate.json5", ".gitlab/renovate.json");
    }

    // ---------- hygiene ----------

    private bool HasAny(params string[] paths) => paths.Any(p => _head.ByPath.Keys.Any(k => k.Equals(p, StringComparison.OrdinalIgnoreCase)));

    private string? FindRoot(params string[] stems)
    {
        foreach (var f in _head.Files)
        {
            if (f.Path.Contains('/') && !f.Path.StartsWith(".github/", StringComparison.OrdinalIgnoreCase) && !f.Path.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)) continue;
            var name = PathClassifier.FileName(f.Path);
            var dot = name.IndexOf('.', 1);
            var stem = dot > 0 ? name[..dot] : name;
            if (stems.Any(s => stem.Equals(s, StringComparison.OrdinalIgnoreCase))) return f.Path;
        }
        return null;
    }

    private void BuildHygiene()
    {
        var hy = _r.Hygiene;
        void Check(string key, string label, string? found, int weight, string why) =>
            hy.Checklist.Add(new CheckItem(key, label, found is not null, found ?? "", weight, why));

        var ci = _head.Files.Select(f => PathClassifier.CiSystem(f.Path)).FirstOrDefault(s => s is not null);
        var tests = _head.Files.Where(f => f.Kind == FileKind.Test).OrderBy(f => PathClassifier.IsDocs(f.Path)).FirstOrDefault()?.Path;
        var lint = _head.Files.Select(f => f.Path).FirstOrDefault(p => !p.Contains('/') && LintConfig().IsMatch(p));
        var lockfile = _head.Files.Select(f => f.Path).FirstOrDefault(PathClassifier.IsLockfile);
        var hasManifests = _head.Files.Any(f => PathClassifier.ManifestEcosystem(f.Path) is "npm" or "Cargo" or "Bundler" or "Composer" or "Go modules" or "pip" or "Python");
        var templates = _head.Files.Select(f => f.Path).FirstOrDefault(p =>
            p.StartsWith(".github/ISSUE_TEMPLATE", StringComparison.OrdinalIgnoreCase) || p.Contains("PULL_REQUEST_TEMPLATE", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith(".gitlab/issue_templates/", StringComparison.Ordinal) || p.StartsWith(".gitlab/merge_request_templates/", StringComparison.Ordinal));
        var owners = _head.Files.Select(f => f.Path).FirstOrDefault(p => p is "CODEOWNERS" or ".github/CODEOWNERS" or "docs/CODEOWNERS" or ".gitlab/CODEOWNERS");
        var bot = _r.Security.HasDependencyBot ? "configured" : null;

        Check("readme", "README", FindRoot("README"), 3, "The front door: what this is and how to run it.");
        Check("license", "Licence", FindRoot("LICENSE", "LICENCE", "COPYING", "UNLICENSE"), 3, "Without one, nobody else may legally use the code.");
        Check("gitignore", ".gitignore", _head.ByPath.ContainsKey(".gitignore") ? ".gitignore" : null, 2, "Keeps build output and local settings out of history.");
        Check("ci", "Continuous integration", ci, 3, "Every change is built and tested by a machine, not by hope.");
        Check("tests", "Automated tests", tests, 3, "A test suite is what makes change safe.");
        Check("security", "Security policy", _r.Security.HasSecurityPolicy ? "SECURITY.md" : null, 2, "Tells researchers how to report a vulnerability privately.");
        Check("contributing", "Contributing guide", FindRoot("CONTRIBUTING"), 1, "Lowers the cost of a first contribution.");
        Check("conduct", "Code of conduct", FindRoot("CODE_OF_CONDUCT"), 1, "Sets expectations for the community.");
        Check("codeowners", "CODEOWNERS", owners, 1, "Routes reviews to the people who know the code.");
        Check("changelog", "Changelog", FindRoot("CHANGELOG", "CHANGES", "HISTORY", "RELEASES", "NEWS"), 1, "Lets users see what changed between releases.");
        Check("lint", "Formatter or linter config", lint, 1, "A shared style ends style debates in review.");
        if (hasManifests) Check("lockfile", "Dependency lockfile", lockfile, 2, "Pins the exact versions that were tested.");
        Check("depbot", "Dependency update bot", bot, 1, "Dependabot or Renovate keeps dependencies from going stale.");
        Check("templates", "Issue / PR templates", templates, 1, "Reports and pull requests arrive with the facts needed.");
        hy.ChecklistScore = (int)Math.Round(Pct(hy.Checklist.Where(c => c.Present).Sum(c => c.Weight), hy.Checklist.Sum(c => c.Weight)));

        var junk = _head.Files.Select(f => (f.Path, Kind: PathClassifier.JunkKind(f.Path))).Where(x => x.Kind is not null).ToList();
        hy.JunkFiles = junk.Count;
        hy.JunkKinds = junk.GroupBy(x => x.Kind!).Select(g => new FileCount(g.Key, g.Count())).OrderByDescending(k => k.Count).ToList();
        hy.JunkExamples = junk.Take(8).Select(x => x.Path).ToList();

        var others = _h.Branches.Where(b => b.Name != _h.DefaultBranch).ToList();
        hy.Branches = new BranchSignals
        {
            Total = _h.Branches.Count,
            Merged = others.Count(b => b.Merged),
            Unmerged = others.Count(b => !b.Merged),
            Stale = others.Count(b => (_now - b.Date).TotalDays > 90),
            Items = others.OrderBy(b => b.Date).Take(20)
                .Select(b => new BranchPoint(b.Name, b.Date, b.Author, b.Merged, Math.Max(0, (int)(_now - b.Date).TotalDays))).ToList(),
        };
        hy.Submodules = _head.Submodules;
        hy.UsesLfs = _head.UsesLfs;
    }

    [GeneratedRegex(@"^(\.editorconfig|\.eslintrc.*|eslint\.config\..*|\.prettierrc.*|prettier\.config\..*|biome\.jsonc?|\.rubocop\.yml|\.pylintrc|ruff\.toml|\.flake8|setup\.cfg|tox\.ini|\.golangci\.ya?ml|rustfmt\.toml|\.rustfmt\.toml|clippy\.toml|\.clang-format|\.clang-tidy|\.stylelintrc.*|\.pre-commit-config\.yaml|stylecop\.json|\.swiftlint\.yml|detekt\.yml|checkstyle\.xml|phpcs\.xml.*|\.php-cs-fixer.*|Directory\.Build\.props|\.globalconfig)$", RegexOptions.IgnoreCase)]
    private static partial Regex LintConfig();
}
