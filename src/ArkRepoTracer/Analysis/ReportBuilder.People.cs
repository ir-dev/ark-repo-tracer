using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    private void GatherPeople()
    {
        foreach (var c in _commits)
        {
            if (!_people.TryGetValue(c.Who, out var p)) _people[c.Who] = p = new PersonStat { Who = c.Who };
            p.Commits++;
            if (c.AuthorDate < p.First) p.First = c.AuthorDate;
            if (c.AuthorDate > p.Last) p.Last = c.AuthorDate;
            p.Days[Day(c.AuthorDate)] = p.Days.GetValueOrDefault(Day(c.AuthorDate)) + 1;
            p.Months[Month(c.AuthorDate)] = p.Months.GetValueOrDefault(Month(c.AuthorDate)) + 1;
            p.Offsets[c.AuthorDate.Offset] = p.Offsets.GetValueOrDefault(c.AuthorDate.Offset) + 1;
            if (c.IsMerge) { p.Merges++; continue; }
            if (c.Ai is not null) p.AiCommits++;

            p.Added += c.Added;
            p.Deleted += c.Deleted;
            if (c.Type == "fix") p.Fixes++;
            if (c.Type == "docs") p.Docs++;
            if (c.Type == "test") p.Tests++;
            if (Weekday(c.AuthorDate) >= 5) p.Weekend++;
            if (c.AuthorDate.Hour is < 6 or >= 22) p.OffHours++;
            p.Sizes.Add(EffectiveLines(c));
            if (c.MessageScore >= 0) { p.MessageScoreSum += c.MessageScore; p.MessageScoreCount++; }
            foreach (var f in c.Files)
            {
                p.Files.Add(f.Path);
                var area = PathClassifier.TopDirectory(f.Path);
                p.Areas[area] = p.Areas.GetValueOrDefault(area) + 1;
                if (PathClassifier.Language(f.Path) is { } lang && PathClassifier.IsProgrammingLanguage(lang))
                    p.Languages[lang] = p.Languages.GetValueOrDefault(lang) + 1;
            }
        }
    }

    private void BuildPeople()
    {
        GatherPeople();
        var s = _r.People;
        var humans = _people.Values.Where(p => !p.Who.IsBot).OrderByDescending(p => p.Commits).ToList();
        var bots = _people.Values.Where(p => p.Who.IsBot).OrderByDescending(p => p.Commits).ToList();
        var humanCommits = Math.Max(1, humans.Sum(p => p.Commits));

        BuildBusFactor(s.BusFactor);

        var sparkMonths = MonthsBetween(_last.AddMonths(-23), _last).ToList();
        var rank = 0;
        foreach (var p in humans.Concat(bots).Take(200))
        {
            var idle = (_now - p.Last).TotalDays;
            var sizes = p.Sizes.OrderBy(v => v).ToList();
            var c = new Contributor
            {
                Rank = ++rank,
                Name = p.Who.Name,
                Email = MaskEmail(p.Who.Email),
                Domain = DomainOf(p.Who.Email),
                IsBot = p.Who.IsBot,
                Commits = p.Commits,
                SharePct = Pct(p.Commits, _commits.Count),
                Added = p.Added,
                Deleted = p.Deleted,
                Files = p.Files.Count,
                First = p.First,
                Last = p.Last,
                ActiveDays = p.Days.Count,
                Status = idle <= 90 ? "active" : idle <= 365 ? "occasional" : idle <= 730 ? "dormant" : "departed",
                Spark = sparkMonths.Select(m => p.Months.GetValueOrDefault(m)).ToArray(),
                TopArea = p.Areas.Count == 0 ? "" : p.Areas.MaxBy(kv => kv.Value).Key,
                TopLanguage = p.Languages.Count == 0 ? "" : p.Languages.MaxBy(kv => kv.Value).Key,
                FixPct = Pct(p.Fixes, p.Commits - p.Merges),
                MedianCommitLines = sizes.Count == 0 ? 0 : (int)sizes[sizes.Count / 2],
                MessageScore = p.MessageScoreCount == 0 ? 0 : (int)(p.MessageScoreSum / p.MessageScoreCount),
                OffHoursPct = Pct(p.OffHours, p.Commits - p.Merges),
                Aliases = Math.Max(p.Who.Emails.Count, p.Who.Names.Count),
                OwnedFiles = p.OwnedFiles,
                TimeZone = p.Offsets.Count == 0 ? "" : FormatOffset(p.Offsets.MaxBy(kv => kv.Value).Key),
                AiCommits = p.AiCommits,
            };
            c.Badges = BadgesFor(p, c);
            s.Contributors.Add(c);
        }

        s.TotalPeople = humans.Count;
        s.MergedIdentities = _h.MergedIdentities;
        s.Top1Pct = humans.Count == 0 ? 0 : Pct(humans[0].Commits, humanCommits);
        s.Top3Pct = Pct(humans.Take(3).Sum(p => p.Commits), humanCommits);
        s.Gini = Gini(humans.Select(p => (double)p.Commits).ToList());
        s.OneAndDonePct = Pct(humans.Count(p => p.Commits == 1), humans.Count);
        s.Newcomers12Months = humans.Count(p => (_now - p.First).TotalDays <= 365);
        s.Active90 = humans.Count(p => (_now - p.Last).TotalDays <= 90);
        s.BotNames = bots.Select(b => b.Who.Name).Take(12).ToList();
        s.BotCommitPct = Pct(bots.Sum(b => b.Commits), _commits.Count);
        s.CoAuthoredCommits = _commits.Count(c => c.CoAuthors.Length > 0);

        s.Domains = humans.GroupBy(p => DomainOf(p.Who.Email)).Where(g => g.Key.Length > 0)
            .Select(g => new DomainPoint(g.Key, g.Count(), g.Sum(p => p.Commits)))
            .OrderByDescending(d => d.People).ThenByDescending(d => d.Commits).Take(10).ToList();

        var joined = humans.GroupBy(p => Quarter(p.First)).ToDictionary(g => g.Key, g => g.Count());
        var left = humans.Where(p => (_now - p.Last).TotalDays > 180).GroupBy(p => Quarter(p.Last)).ToDictionary(g => g.Key, g => g.Count());
        var active = _human.GroupBy(c => Quarter(c.AuthorDate)).ToDictionary(g => g.Key, g => g.Select(c => c.Who).Distinct().Count());
        foreach (var q in QuartersBetween(_first, _last, 40))
            s.Quarterly.Add(new QuarterPeople(q, active.GetValueOrDefault(q), joined.GetValueOrDefault(q), left.GetValueOrDefault(q)));

        BuildCollaboration(s, humans.Take(40).Select(p => p.Who).ToHashSet());
    }

    /// <summary>
    /// The truck factor of Avelino et al. (2016): a developer "authors" a file when their degree of authorship
    /// (who created it, how much of its history is theirs, how much is everyone else's) is close to the file's
    /// highest. Authors are then removed, most-prolific first, until more than half the files have no author left.
    /// </summary>
    private void BuildBusFactor(BusFactor bf)
    {
        var considered = _head.Files.Where(f => f.Kind == FileKind.Code && _files.ContainsKey(f.Path)).ToList();
        if (considered.Count < 5)
            considered = _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test or FileKind.Config or FileKind.Docs or FileKind.Build && _files.ContainsKey(f.Path)).ToList();
        bf.FilesConsidered = considered.Count;
        if (considered.Count == 0) return;

        var authorsOf = new Dictionary<string, List<Identity>>(considered.Count, StringComparer.Ordinal);
        var single = 0;
        foreach (var file in considered)
        {
            var stat = _files[file.Path];
            var humans = stat.Touches.Where(t => !t.Key.IsBot).ToList();
            if (humans.Count == 1) single++;
            var total = humans.Sum(t => t.Value);
            var doa = humans.Select(t => (Who: t.Key, Doa: 3.293 + (stat.Creator == t.Key ? 1.098 : 0) + 0.164 * t.Value - 0.321 * Math.Log(1 + total - t.Value))).ToList();
            if (doa.Count == 0) { authorsOf[file.Path] = []; continue; }
            var max = doa.Max(d => d.Doa);
            authorsOf[file.Path] = doa.Where(d => d.Doa >= 3.293 && d.Doa / max > 0.75).Select(d => d.Who).ToList();
        }
        bf.SingleAuthorPct = Pct(single, considered.Count);

        var owned = new Dictionary<Identity, int>();
        foreach (var list in authorsOf.Values)
            foreach (var who in list) owned[who] = owned.GetValueOrDefault(who) + 1;
        foreach (var (who, n) in owned)
            if (_people.TryGetValue(who, out var p)) p.OwnedFiles = n;

        var removed = new HashSet<Identity>();
        var remaining = new Dictionary<Identity, int>(owned);
        int Covered() => authorsOf.Values.Count(list => list.Any(a => !removed.Contains(a)));
        while (remaining.Count > 0 && Covered() > considered.Count / 2.0)
        {
            var next = remaining.MaxBy(kv => kv.Value).Key;
            removed.Add(next);
            remaining.Remove(next);
            if (removed.Count >= 50) break;
        }
        bf.Value = removed.Count;
        bf.People = removed.Select(r => r.Name).Take(10).ToList();
        bf.CoveredPct = Pct(authorsOf.Values.Count(list => list.Any(removed.Contains)), considered.Count);

        // Orphans: files whose every author has been silent for over a year.
        bool Gone(Identity who) => _people.TryGetValue(who, out var p) && (_now - p.Last).TotalDays > 365;
        var orphans = considered.Where(f => authorsOf[f.Path].Count > 0 && authorsOf[f.Path].All(Gone)).ToList();
        bf.OrphanedPct = Pct(orphans.Count, considered.Count);
        bf.Orphans = orphans.OrderByDescending(f => f.Lines).Take(10).Select(f =>
        {
            var owner = authorsOf[f.Path][0];
            return new OrphanFile(f.Path, Math.Max(0, f.Lines), owner.Name, (int)(_now - _people[owner].Last).TotalDays);
        }).ToList();
    }

    private void BuildCollaboration(PeopleSection s, HashSet<Identity> top)
    {
        var pairs = new Dictionary<(int, int), int>();
        foreach (var file in _head.Files.Where(f => f.Kind is FileKind.Code or FileKind.Test))
        {
            if (!_files.TryGetValue(file.Path, out var stat)) continue;
            var who = stat.Touches.Keys.Where(top.Contains).OrderBy(w => w.Id).ToList();
            if (who.Count is < 2 or > 8) continue;
            for (var i = 0; i < who.Count; i++)
                for (var j = i + 1; j < who.Count; j++)
                    pairs[(who[i].Id, who[j].Id)] = pairs.GetValueOrDefault((who[i].Id, who[j].Id)) + 1;
        }
        var byId = top.ToDictionary(t => t.Id);
        s.Collaboration = pairs.OrderByDescending(kv => kv.Value).Take(12)
            .Select(kv => new PairPoint(byId[kv.Key.Item1].Name, byId[kv.Key.Item2].Name, kv.Value)).ToList();
    }

    private List<string> BadgesFor(PersonStat p, Contributor c)
    {
        var badges = new List<string>();
        var own = p.Commits - p.Merges;
        if (p.First == _first) badges.Add("Founder");
        if (c.Rank == 1 && !c.IsBot) badges.Add("Captain");
        if (own >= 20 && c.OffHoursPct >= 35) badges.Add("Night owl");
        if (own >= 20 && Pct(p.Weekend, own) >= 35) badges.Add("Weekend sailor");
        if (own >= 20 && c.FixPct >= 40) badges.Add("Firefighter");
        if (p.Deleted > p.Added && p.Deleted >= 1000) badges.Add("Janitor");
        if (own >= 10 && Pct(p.Docs, own) >= 30) badges.Add("Scribe");
        if (own >= 10 && Pct(p.Tests, own) >= 20) badges.Add("Test champion");
        if (p.Languages.Count >= 5) badges.Add("Polyglot");
        if ((p.Last - p.First).TotalDays >= 3 * 365) badges.Add("Veteran");
        if ((_now - p.First).TotalDays <= 90) badges.Add("New crew");
        if (p.MessageScoreCount >= 20 && c.MessageScore >= 85) badges.Add("Wordsmith");
        return badges;
    }

    internal static string MaskEmail(string email)
    {
        var at = email.LastIndexOf('@');
        if (at <= 0) return email.Length == 0 ? "" : "•••";
        return $"{email[0]}•••{email[at..]}";
    }

    internal static string DomainOf(string email)
    {
        var at = email.LastIndexOf('@');
        return at < 0 || at == email.Length - 1 ? "" : email[(at + 1)..].ToLowerInvariant();
    }

    internal static double Gini(List<double> values)
    {
        if (values.Count < 2) return 0;
        values.Sort();
        double cumulative = 0, weighted = 0;
        for (var i = 0; i < values.Count; i++)
        {
            cumulative += values[i];
            weighted += (i + 1) * values[i];
        }
        if (cumulative <= 0) return 0;
        return Math.Round((2 * weighted) / (values.Count * cumulative) - (values.Count + 1.0) / values.Count, 2);
    }
}
