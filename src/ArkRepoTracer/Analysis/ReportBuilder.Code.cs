using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    private void BuildCode()
    {
        var code = _r.Code;
        code.LinesEstimated = _head.LinesEstimated;

        // Languages at HEAD, by lines.
        var spoken = _head.Files.Where(f => f.Language is not null && f.Kind is not (FileKind.Generated or FileKind.Asset)).ToList();
        var totalLines = Math.Max(1, spoken.Sum(f => (long)Math.Max(0, f.Lines)));
        var langs = spoken.GroupBy(f => f.Language!)
            .Select(g => new LanguagePoint(g.Key, g.Count(), g.Sum(f => (long)Math.Max(0, f.Lines)), g.Sum(f => f.Size), 0))
            .OrderByDescending(l => l.Lines).ToList();
        var shown = langs.Take(11).ToList();
        if (langs.Count > 11)
            shown.Add(new LanguagePoint("Other", langs.Skip(11).Sum(l => l.Files), langs.Skip(11).Sum(l => l.Lines), langs.Skip(11).Sum(l => l.Bytes), 0));
        code.Languages = shown.Select(l => l with { Pct = Pct(l.Lines, totalLines) }).ToList();

        foreach (var g in _head.Files.GroupBy(f => f.Kind))
        {
            code.FilesByKind[g.Key.ToString()] = g.Count();
            code.LinesByKind[g.Key.ToString()] = g.Sum(f => (long)Math.Max(0, f.Lines));
        }

        // Growth: net lines landed on the default branch, month by month.
        var net = _work.Where(c => c.OnDefault).GroupBy(c => Month(c.AuthorDate))
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Files.Where(f => !f.Binary && !PathClassifier.IsGenerated(f.Path)).Sum(f => (long)f.Added - f.Deleted)));
        long running = 0;
        foreach (var m in MonthsBetween(_first, _last))
        {
            running += net.GetValueOrDefault(m);
            code.Growth.Add(new GrowthPoint(m, running, 0));
        }

        BuildHotspots(code);
        BuildCoupling(code);

        // Age of the code: when each file at HEAD was last touched.
        (string Label, double MaxDays)[] buckets =
            [("Under a month", 30), ("1–6 months", 182), ("6–12 months", 365), ("1–2 years", 730), ("2–5 years", 1826), ("Over 5 years", double.MaxValue)];
        var ages = buckets.Select(b => (b.Label, Files: 0, Lines: 0L)).ToArray();
        foreach (var f in _head.Files.Where(f => f.Kind is not (FileKind.Generated or FileKind.Asset)))
        {
            if (!_files.TryGetValue(f.Path, out var stat)) continue;
            var days = (_now - stat.Last).TotalDays;
            var i = Array.FindIndex(buckets, b => days <= b.MaxDays);
            if (i < 0) i = buckets.Length - 1;
            ages[i] = (ages[i].Label, ages[i].Files + 1, ages[i].Lines + Math.Max(0, f.Lines));
        }
        code.Age = ages.Select(a => new AgeBucket(a.Label, a.Files, a.Lines)).ToList();

        code.LargestFiles = _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test && f.Lines > 0)
            .OrderByDescending(f => f.Lines).Take(10).Select(f => new FilePoint(f.Path, f.Lines, f.Size)).ToList();

        code.Directories = _head.Files.Where(f => f.Kind is not FileKind.Generated).GroupBy(f => PathClassifier.TopDirectory(f.Path))
            .Select(g =>
            {
                var stats = g.Select(f => _files.GetValueOrDefault(f.Path)).Where(st => st is not null).Select(st => st!).ToList();
                var touches = new Dictionary<Identity, int>();
                foreach (var st in stats)
                    foreach (var (who, n) in st.Touches)
                        if (!who.IsBot) touches[who] = touches.GetValueOrDefault(who) + n;
                var owner = touches.Count == 0 ? default : touches.MaxBy(kv => kv.Value);
                return new DirectoryPoint(g.Key, g.Count(), g.Sum(f => (long)Math.Max(0, f.Lines)), stats.Sum(st => st.Commits),
                    stats.Sum(st => st.Added + st.Deleted), touches.Count, owner.Key?.Name ?? "", Pct(owner.Value, touches.Values.Sum()));
            })
            .OrderByDescending(d => d.Lines).Take(14).ToList();

        // One row per path: a lockfile rewritten fifty times is one finding, not fifty. "At HEAD" is about the path:
        // old versions of a file that is still there (a busy README, a lockfile) are its history, not dead weight.
        // Dead weight is what sits at paths that are gone, the same measure the ARK score's Footprint uses.
        code.BiggestBlobs = _head.BiggestBlobs.GroupBy(b => b.Path, StringComparer.Ordinal)
            .Select(g => new BlobPoint(g.Key, g.Max(b => b.Size), _head.ByPath.ContainsKey(g.Key), g.Count()))
            .OrderByDescending(b => b.Bytes).Take(12).ToList();
        code.HistoryBlobBytes = _head.HistoryBlobBytes;
        code.DeadWeightBytes = _head.BiggestBlobs.Where(b => !_head.ByPath.ContainsKey(b.Path)).Sum(b => b.Size);
    }

    /// <summary>Hotspots after Tornhill: code that is both complicated and changed often is where defects and cost concentrate.</summary>
    private void BuildHotspots(CodeSection code)
    {
        var candidates = _head.Files.Where(f => f.Kind == FileKind.Code && f.Lines > 0 && _files.ContainsKey(f.Path)).ToList();
        if (candidates.Count == 0)
            candidates = _head.Files.Where(f => f.Kind is not (FileKind.Generated or FileKind.Asset) && f.Lines > 0 && _files.ContainsKey(f.Path)).ToList();
        if (candidates.Count == 0) return;

        var maxCommits = Math.Log(1 + candidates.Max(f => _files[f.Path].Commits));
        var maxComplexity = Math.Log(1 + candidates.Max(f => Math.Max(f.Complexity, f.Lines)));
        code.Hotspots = candidates.Select(f =>
            {
                var st = _files[f.Path];
                var humans = st.Touches.Where(t => !t.Key.IsBot).ToList();
                var score = maxCommits <= 0 || maxComplexity <= 0 ? 0
                    : 100 * (Math.Log(1 + st.Commits) / maxCommits) * (Math.Log(1 + Math.Max(f.Complexity, f.Lines)) / maxComplexity);
                return new Hotspot
                {
                    Path = f.Path, Commits = st.Commits, Churn = st.Added + st.Deleted, Lines = f.Lines, Authors = humans.Count,
                    FixCommits = st.FixCommits, Complexity = f.Complexity, LastChanged = st.Last, Score = (int)Math.Round(score),
                    Owner = humans.Count == 0 ? "" : humans.MaxBy(t => t.Value).Key.Name,
                };
            })
            .Where(h => h.Commits >= 2)
            .OrderByDescending(h => h.Score).ThenByDescending(h => h.Commits).Take(25).ToList();

        var touches = candidates.Select(f => _files[f.Path].Commits).OrderByDescending(n => n).ToList();
        var top = Math.Max(1, touches.Count / 10);
        code.ChurnTop10PctShare = Pct(touches.Take(top).Sum(), touches.Sum());
    }

    /// <summary>Temporal coupling: files that keep changing in the same commit, most interesting when they live in different modules.</summary>
    private void BuildCoupling(CodeSection code)
    {
        var tracked = _head.Files
            .Where(f => f.Kind is FileKind.Code or FileKind.Test or FileKind.Config && _files.TryGetValue(f.Path, out var st) && st.Commits >= 5)
            .OrderByDescending(f => _files[f.Path].Commits).Take(400).ToList();
        if (tracked.Count < 2) return;

        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var solo = new int[tracked.Count];
        // Follow renames backwards so a file's old names count as the same file.
        foreach (var (f, i) in tracked.Select((f, i) => (f, i))) index[f.Path] = i;
        var alias = new Dictionary<string, int>(index, StringComparer.Ordinal);
        for (var k = _work.Count - 1; k >= 0; k--)
            foreach (var f in _work[k].Files)
                if (f.OldPath is not null && alias.TryGetValue(f.Path, out var id)) alias.TryAdd(f.OldPath, id);

        var shared = new Dictionary<long, int>();
        var present = new List<int>();
        foreach (var c in _work)
        {
            if (c.Files.Length is < 2 or > 30) continue;
            present.Clear();
            foreach (var f in c.Files)
                if (alias.TryGetValue(f.Path, out var id) && !present.Contains(id)) present.Add(id);
            foreach (var id in present) solo[id]++;
            for (var i = 0; i < present.Count; i++)
                for (var j = i + 1; j < present.Count; j++)
                {
                    var key = present[i] < present[j] ? (long)present[i] << 32 | (uint)present[j] : (long)present[j] << 32 | (uint)present[i];
                    shared[key] = shared.GetValueOrDefault(key) + 1;
                }
        }

        code.Coupling = shared.Where(kv => kv.Value >= 5)
            .Select(kv =>
            {
                var a = tracked[(int)(kv.Key >> 32)];
                var b = tracked[(int)(kv.Key & 0xffffffff)];
                var degree = kv.Value / (double)Math.Max(1, Math.Min(solo[(int)(kv.Key >> 32)], solo[(int)(kv.Key & 0xffffffff)]));
                // A test changing with the code it tests is the design working, not something hidden.
                if ((a.Kind == FileKind.Test) != (b.Kind == FileKind.Test)) return null;
                var cross = PathClassifier.Module(a.Path) != PathClassifier.Module(b.Path);
                return new CouplingPair(a.Path, b.Path, kv.Value, Math.Round(Math.Min(1, degree) * 100, 0), cross);
            })
            .Where(p => p is not null && p.Degree >= 50).Select(p => p!)
            .OrderByDescending(p => p.CrossModule).ThenByDescending(p => p.Shared * p.Degree).Take(15).ToList();
    }

    // ---------- quality ----------

    private static string Fold(string type) => type switch
    {
        "feat" => "feat", "fix" => "fix", "refactor" => "refactor", "docs" => "docs", "test" => "test",
        "build" or "deps" => "tooling", "merge" => "merge", _ => "other",
    };

    private void BuildQuality()
    {
        var q = _r.Quality;
        q.Taxonomy = _commits.GroupBy(c => c.Type).Select(g => new TypePoint(g.Key, g.Count(), Pct(g.Count(), _commits.Count)))
            .OrderByDescending(t => t.Commits).ToList();
        var byQuarter = _commits.GroupBy(c => Quarter(c.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
        var quarters = QuartersBetween(_first, _last, 24).ToList();
        foreach (var quarter in quarters)
            q.TaxonomyQuarterly.Add(new QuarterTypes(quarter, byQuarter.TryGetValue(quarter, out var list)
                ? list.GroupBy(c => Fold(c.Type)).ToDictionary(g => g.Key, g => g.Count()) : []));
        q.ConventionalPct = Pct(_work.Count(c => c.Conventional), _work.Count);
        q.MergeCommitPct = Pct(_commits.Count(c => c.IsMerge), _commits.Count);
        // Of everything that landed on the default branch (its first-parent chain), how much came through a pull or merge request.
        q.PullRequestPct = Pct(_mainline.Count(c => c.HasPrRef), _mainline.Count);

        // Messages (people only; a bot's message says nothing about the team's habits).
        var m = q.Messages;
        if (_human.Count > 0)
        {
            m.AverageScore = (int)Math.Round(_human.Average(c => (double)c.MessageScore));
            m.MedianSubjectLength = (int)Median(_human.Select(c => (double)c.Subject.Length));
            m.WithBodyPct = Pct(_human.Count(c => c.BodyLength > 20), _human.Count);
            m.IssueRefPct = Pct(_human.Count(c => c.HasIssueRef || c.HasPrRef), _human.Count);
            m.VaguePct = Pct(_human.Count(c => c.Vague), _human.Count);
            m.OverlongPct = Pct(_human.Count(c => c.Subject.Length > 72), _human.Count);
            m.VagueExamples = _human.Where(c => c.Vague).GroupBy(c => c.Subject.Trim().ToLowerInvariant())
                .OrderByDescending(g => g.Count()).Take(8).Select(g => $"“{Clip(g.First().Subject.Trim(), 40)}” × {g.Count()}").ToList();
            (string Label, int Max)[] bands = [("1–10", 10), ("11–30", 30), ("31–50", 50), ("51–72", 72), ("73–100", 100), ("100+", int.MaxValue)];
            m.SubjectLengths = bands.Select((b, i) => new BucketPoint(b.Label,
                _human.Count(c => c.Subject.Length <= b.Max && (i == 0 || c.Subject.Length > bands[i - 1].Max)))).ToList();
            var humanByQuarter = _human.GroupBy(c => Quarter(c.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
            m.ScoreQuarterly = quarters.Where(humanByQuarter.ContainsKey)
                .Select(k => new QuarterValue(k, Math.Round(humanByQuarter[k].Average(c => (double)c.MessageScore), 0), humanByQuarter[k].Count)).ToList();
        }

        // Commit sizes.
        var sizes = _human.Select(c => (Commit: c, Lines: EffectiveLines(c))).ToList();
        var sorted = sizes.Select(x => (double)x.Lines).OrderBy(v => v).ToList();
        var sz = q.Sizes;
        sz.MedianLines = (int)Median(sorted);
        sz.P90Lines = (int)Percentile(sorted, 0.9);
        sz.MedianFiles = Median(_human.Select(c => (double)c.Files.Length));
        (string Label, long Max)[] sizeBands = [("XS · up to 10 lines", 10), ("S · 11–50", 50), ("M · 51–250", 250), ("L · 251–1,000", 1000), ("XL · over 1,000", long.MaxValue)];
        sz.Buckets = sizeBands.Select((b, i) => new BucketPoint(b.Label, sizes.Count(x => x.Lines <= b.Max && (i == 0 || x.Lines > sizeBands[i - 1].Max)))).ToList();
        var giants = sizes.Where(x => x.Lines > 2000 || x.Commit.Files.Count(f => !PathClassifier.IsGenerated(f.Path)) > 100).ToList();
        sz.GiantPct = Pct(giants.Count, sizes.Count);
        sz.Giants = giants.OrderByDescending(x => x.Lines).Take(8).Select(x => Point(x.Commit)).ToList();

        BuildTests(q.Tests, quarters);

        var reworkTotal = _reworkByQuarter.Values.Aggregate((Rework: 0L, Added: 0L), (acc, v) => (acc.Rework + v.Rework, acc.Added + v.Added));
        q.ReworkPct = Pct(reworkTotal.Rework, reworkTotal.Added);
        q.ReworkQuarterly = quarters.Where(k => _reworkByQuarter.TryGetValue(k, out var v) && v.Added >= 200)
            .Select(k => new QuarterValue(k, Pct(_reworkByQuarter[k].Rework, _reworkByQuarter[k].Added), (int)Math.Min(int.MaxValue, _reworkByQuarter[k].Added))).ToList();

        BuildDebt(q, quarters);
        BuildDependencies(q.Dependencies);
    }

    private void BuildTests(TestSignals t, List<string> quarters)
    {
        var code = _head.Files.Where(f => f.Kind == FileKind.Code).ToList();
        var tests = _head.Files.Where(f => f.Kind == FileKind.Test).ToList();
        t.TestFiles = tests.Count;
        t.TestFilePct = Pct(tests.Count, code.Count + tests.Count);
        var codeLines = code.Sum(f => (long)Math.Max(0, f.Lines));
        var testLines = tests.Sum(f => (long)Math.Max(0, f.Lines));
        t.TestLinePct = Pct(testLines, codeLines + testLines);

        static bool TouchesCode(CommitInfo c) => c.Files.Any(f => PathClassifier.Kind(f.Path) == FileKind.Code);
        static bool TouchesTests(CommitInfo c) => c.Files.Any(f => PathClassifier.IsTest(f.Path));
        var codeCommits = _human.Where(TouchesCode).Select(c => (Commit: c, Tests: TouchesTests(c))).ToList();
        t.CodeCommitsWithTestsPct = Pct(codeCommits.Count(x => x.Tests), codeCommits.Count);
        var byQuarter = codeCommits.GroupBy(x => Quarter(x.Commit.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
        t.Quarterly = quarters.Where(k => byQuarter.TryGetValue(k, out var l) && l.Count >= 5)
            .Select(k => new QuarterValue(k, Pct(byQuarter[k].Count(x => x.Tests), byQuarter[k].Count), byQuarter[k].Count)).ToList();

        t.SkippedAtHead = _head.Files.Sum(f => f.SkippedTests);
        t.SkipsAdded = _in.Patches.PerCommit.Values.Sum(s => s.SkipsAdded);
        t.SkippedFiles = _head.Files.Where(f => f.SkippedTests > 0).OrderByDescending(f => f.SkippedTests).Take(6)
            .Select(f => new FileCount(f.Path, f.SkippedTests)).ToList();
    }

    private void BuildDebt(QualitySection q, List<string> quarters)
    {
        var d = q.Debt;
        d.Todo = _head.Files.Sum(f => f.Todo);
        d.Fixme = _head.Files.Sum(f => f.Fixme);
        d.Hack = _head.Files.Sum(f => f.Hack);
        d.Total = d.Todo + d.Fixme + d.Hack;
        var kloc = _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test).Sum(f => (long)Math.Max(0, f.Lines)) / 1000.0;
        d.PerKloc = kloc <= 0 ? 0 : Math.Round(d.Total / kloc, 1);
        d.TopFiles = _head.Files.Where(f => f.Todo + f.Fixme + f.Hack > 0).OrderByDescending(f => f.Todo + f.Fixme + f.Hack).Take(8)
            .Select(f => new FileCount(f.Path, f.Todo + f.Fixme + f.Hack)).ToList();

        var monthly = new Dictionary<string, int>(StringComparer.Ordinal);
        var suppressedByQuarter = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (sha, s) in _in.Patches.PerCommit)
        {
            if (!_h.BySha.TryGetValue(sha, out var c)) continue;
            d.AddedInHistory += s.DebtAdded;
            d.RemovedInHistory += s.DebtRemoved;
            if (c.OnDefault && s.DebtAdded != s.DebtRemoved)
                monthly[Month(c.AuthorDate)] = monthly.GetValueOrDefault(Month(c.AuthorDate)) + s.DebtAdded - s.DebtRemoved;
            if (s.SuppressionsAdded > 0)
                suppressedByQuarter[Quarter(c.AuthorDate)] = suppressedByQuarter.GetValueOrDefault(Quarter(c.AuthorDate)) + s.SuppressionsAdded;
            q.Suppressions.AddedInHistory += s.SuppressionsAdded;
        }
        long running = 0;
        foreach (var m in MonthsBetween(_first, _last))
        {
            running += monthly.GetValueOrDefault(m);
            d.Trend.Add(new GrowthPoint(m, Math.Max(0, running), 0));
        }

        var sup = q.Suppressions;
        sup.AtHead = _head.Files.Sum(f => f.Suppressions);
        sup.ByKind = _head.SuppressionKinds.OrderByDescending(kv => kv.Value).Take(10).Select(kv => new BucketPoint(kv.Key, kv.Value)).ToList();
        sup.TopFiles = _head.Files.Where(f => f.Suppressions > 0).OrderByDescending(f => f.Suppressions).Take(8)
            .Select(f => new FileCount(f.Path, f.Suppressions)).ToList();
        sup.AddedQuarterly = quarters.Select(k => new QuarterValue(k, suppressedByQuarter.GetValueOrDefault(k), 0)).ToList();
    }

    private void BuildDependencies(DependencySignals dep)
    {
        var manifests = _head.Files.Where(f => PathClassifier.ManifestEcosystem(f.Path) is not null && f.Kind != FileKind.Generated).ToList();
        dep.Manifests = manifests.Count;
        dep.Lockfiles = _head.Files.Count(f => PathClassifier.IsLockfile(f.Path));
        dep.Ecosystems = manifests.Select(f => PathClassifier.ManifestEcosystem(f.Path)!).Distinct().OrderBy(e => e).ToList();

        var updates = _work.Where(c => c.Type == "deps" || c.Files.Length > 0 && c.Files.All(f => PathClassifier.IsDependencyFile(f.Path))).ToList();
        dep.UpdateCommits = updates.Count;
        dep.BotPct = Pct(updates.Count(c => c.Who.IsBot), updates.Count);
        var touching = _work.Where(c => c.Files.Any(f => PathClassifier.IsDependencyFile(f.Path))).ToList();
        dep.DaysSinceLastUpdate = touching.Count == 0 ? null : Math.Max(0, (int)(_now - touching.Max(c => c.AuthorDate)).TotalDays);
        dep.UpdatesPerMonth = Math.Round(updates.Count(c => (_now - c.AuthorDate).TotalDays <= 365) / 12.0, 1);
    }
}
