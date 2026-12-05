using System.Globalization;
using System.Text.RegularExpressions;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    // ---------- story: eras and milestones ----------

    private void BuildStory()
    {
        BuildEras();
        BuildMilestones();

        var o = _r.Overview;
        var a = _r.Activity;
        var age = Humanize(TimeSpan.FromDays(o.AgeDays));
        var pace = a.DaysSinceLastCommit switch
        {
            <= 14 => $"It is under way right now: {o.Commits90:N0} commits in the last 90 days from {o.ActivePeople90} {(o.ActivePeople90 == 1 ? "person" : "people")}.",
            <= 90 => $"It is still moving, with the last commit {a.DaysSinceLastCommit} days ago.",
            <= 365 => $"It has gone quiet: the last commit was {a.DaysSinceLastCommit} days ago.",
            _ => $"It is at anchor: nothing has landed for {Humanize(TimeSpan.FromDays(a.DaysSinceLastCommit))}.",
        };
        var crew = _r.People.TotalPeople switch
        {
            1 => "One person wrote all of it.",
            _ when _r.People.Top1Pct >= 60 => $"{_r.People.Contributors.FirstOrDefault(c => !c.IsBot)?.Name} wrote {_r.People.Top1Pct:0}% of the commits; {_r.People.TotalPeople - 1:N0} others wrote the rest.",
            _ => $"The top three people account for {_r.People.Top3Pct:0}% of the commits.",
        };
        _r.Story.Headline = $"{_r.Repo.Name} spans {age}: {o.Commits:N0} commits by {o.Contributors:N0} {(o.Contributors == 1 ? "person" : "people")}, " +
                            $"leaving {o.Files:N0} files and {o.Lines:N0} lines at HEAD. {pace} {crew}";
    }

    private void BuildEras()
    {
        var months = _r.Activity.Monthly;
        if (months.Count == 0) return;
        var nonZero = months.Where(m => m.Commits > 0).Select(m => (double)m.Commits).ToList();
        var median = Math.Max(1, Median(nonZero));

        // Classify each month, smooth with a three-month vote, then merge runs shorter than three months.
        var kind = months.Select(m => m.Commits < 0.15 * median ? 'q' : m.Commits > 2.0 * median ? 's' : 'n').ToArray();
        var smooth = (char[])kind.Clone();
        for (var i = 1; i < kind.Length - 1; i++)
            if (kind[i - 1] == kind[i + 1] && kind[i] != kind[i - 1]) smooth[i] = kind[i - 1];

        var runs = new List<(int From, int To, char Kind)>();
        for (var i = 0; i < smooth.Length; i++)
        {
            if (runs.Count > 0 && runs[^1].Kind == smooth[i]) runs[^1] = (runs[^1].From, i, smooth[i]);
            else runs.Add((i, i, smooth[i]));
        }
        void MergeAt(int i)
        {
            var into = i > 0 ? i - 1 : 1;
            var (a, b) = (Math.Min(i, into), Math.Max(i, into));
            runs[a] = (runs[a].From, runs[b].To, runs[into].Kind);
            runs.RemoveAt(b);
            for (var k = runs.Count - 1; k > 0; k--)
                if (runs[k].Kind == runs[k - 1].Kind) { runs[k - 1] = (runs[k - 1].From, runs[k].To, runs[k].Kind); runs.RemoveAt(k); }
        }
        for (var guard = 0; guard < 500 && runs.Count > 1; guard++)
        {
            var shortIdx = runs.FindIndex(r => r.To - r.From + 1 < 3);
            if (shortIdx < 0) break;
            MergeAt(shortIdx);
        }
        while (runs.Count > 8)
        {
            var shortest = Enumerable.Range(0, runs.Count).MinBy(i => runs[i].To - runs[i].From);
            MergeAt(shortest);
        }

        var byMonth = _commits.GroupBy(c => Month(c.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            var length = run.To - run.From + 1;
            var commits = Enumerable.Range(run.From, length).SelectMany(m => byMonth.GetValueOrDefault(months[m].Month) ?? []).ToList();
            var people = commits.Where(c => !c.Who.IsBot).GroupBy(c => c.Who).OrderByDescending(g => g.Count()).ToList();
            var isLast = i == runs.Count - 1;
            var (name, k) = (i, run.Kind) switch
            {
                (0, 'q') => ("Slow launch", "launch"),
                (0, _) => ("Launch", "launch"),
                (_, 'q') when isLast && _r.Activity.DaysSinceLastCommit > 180 => ("At anchor", "dormant"),
                (_, 'q') when length >= 6 => ("Dry dock", "dormant"),
                (_, 'q') => ("Becalmed", "quiet"),
                (_, 's') => ("Full sail", "surge"),
                _ when runs[i - 1].Kind == 'q' => ("Second wind", "revival"),
                _ => ("Steady sailing", "steady"),
            };
            var theme = commits.Where(c => !c.IsMerge).GroupBy(c => Fold(c.Type)).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() switch
            {
                "feat" => "new features", "fix" => "bug fixes", "refactor" => "refactoring", "docs" => "documentation",
                "test" => "tests", "tooling" => "build and dependency work", null => "nothing at all", _ => "mixed work",
            };
            var era = new Era
            {
                Name = name, Kind = k, From = months[run.From].Month, To = months[run.To].Month, Months = length,
                Commits = commits.Count, People = people.Count, Crew = people.Take(3).Select(g => g.Key.Name).ToList(), Theme = theme,
            };
            era.Blurb = commits.Count == 0
                ? $"{length} months with no commits."
                : $"{commits.Count:N0} commits from {people.Count} {(people.Count == 1 ? "person" : "people")} in {length} {(length == 1 ? "month" : "months")}" +
                  (era.Crew.Count > 0 ? $", led by {era.Crew[0]}" : "") + $"; mostly {theme}.";
            _r.Story.Eras.Add(era);
        }
    }

    private void BuildMilestones()
    {
        var ms = new List<Milestone>();
        var first = _commits[0];
        ms.Add(new Milestone(first.AuthorDate, "first", "First commit", $"“{Clip(first.Subject, 80)}” by {first.Who.Name}", first.Short));

        foreach (var n in new[] { 100, 1_000, 10_000, 100_000 })
            if (_commits.Count >= n)
                ms.Add(new Milestone(_commits[n - 1].AuthorDate, "count", $"Commit #{n:N0}", $"“{Clip(_commits[n - 1].Subject, 80)}” by {_commits[n - 1].Who.Name}", _commits[n - 1].Short));

        var seen = new HashSet<Identity>();
        var marks = new HashSet<int> { 10, 50, 100, 500, 1000 };
        foreach (var c in _commits)
            if (!c.Who.IsBot && seen.Add(c.Who) && marks.Contains(seen.Count))
                ms.Add(new Milestone(c.AuthorDate, "crew", $"Contributor #{seen.Count:N0} joins", c.Who.Name, c.Short));

        if (_h.Tags.Count > 0)
        {
            var tags = _h.Tags.OrderBy(t => t.Date).ToList();
            ms.Add(new Milestone(tags[0].Date, "tag", "First tag", tags[0].Name));
            var majors = tags.Select(t => (Tag: t, M: MajorTag().Match(t.Name))).Where(x => x.M.Success && x.M.Groups[1].Value != "0")
                .GroupBy(x => x.M.Groups[1].Value).Select(g => g.First().Tag).TakeLast(4);
            foreach (var t in majors)
                if (t != tags[0]) ms.Add(new Milestone(t.Date, "tag", $"Release {t.Name}", "A new major version."));
        }

        CommitInfo? FirstTouching(Func<string, bool> match) => _work.FirstOrDefault(c => c.Files.Any(f => match(f.Path)));
        if (FirstTouching(PathClassifier.IsTest) is { } firstTest && firstTest != first)
            ms.Add(new Milestone(firstTest.AuthorDate, "test", "First tests", $"by {firstTest.Who.Name}", firstTest.Short));
        if (FirstTouching(p => PathClassifier.CiSystem(p) is not null) is { } firstCi)
            ms.Add(new Milestone(firstCi.AuthorDate, "ci", "CI arrives", PathClassifier.CiSystem(firstCi.Files.First(f => PathClassifier.CiSystem(f.Path) is not null).Path)!, firstCi.Short));

        if (_human.Count > 0)
        {
            var biggest = _human.MaxBy(EffectiveLines)!;
            if (EffectiveLines(biggest) >= 500)
                ms.Add(new Milestone(biggest.AuthorDate, "big", "The largest change", $"{EffectiveLines(biggest):N0} lines in {biggest.Files.Length:N0} files: “{Clip(biggest.Subject, 60)}”", biggest.Short));
            var purge = _human.Where(c => c.Deleted >= 1000 && c.Deleted > 3 * c.Added).MaxBy(c => c.Deleted);
            if (purge is not null && purge != biggest)
                ms.Add(new Milestone(purge.AuthorDate, "purge", "The great purge", $"{purge.Deleted:N0} lines removed by {purge.Who.Name}: “{Clip(purge.Subject, 60)}”", purge.Short));
        }

        var a = _r.Activity;
        if (a.BusiestDay is not null && a.BusiestDayCommits >= 10)
            ms.Add(new Milestone(ParseDay(a.BusiestDay), "busy", "The busiest day", $"{a.BusiestDayCommits:N0} commits in one day"));
        if (a.LongestGapDays >= 30 && a.GapTo is not null)
            ms.Add(new Milestone(ParseDay(a.GapTo), "gap", "Back after a long silence", $"{a.LongestGapDays:N0} days without a commit ended here"));

        var last = _commits.Where(c => c.AuthorDate <= _now).MaxBy(c => c.AuthorDate) ?? _commits[^1];
        if (last != first)
            ms.Add(new Milestone(last.AuthorDate, "latest", "Latest commit", $"“{Clip(last.Subject, 80)}” by {last.Who.Name}", last.Short));

        _r.Story.Milestones = ms.OrderBy(m => m.Date).ToList();
    }

    private static DateTimeOffset ParseDay(string day) =>
        new(DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture), TimeSpan.Zero);

    internal static string Humanize(TimeSpan span)
    {
        var days = span.TotalDays;
        if (days < 1) return "less than a day";
        if (days < 60) return $"{days:0} days";
        if (days < 730) return $"{days / 30.44:0} months";
        return $"{days / 365.25:0.#} years";
    }

    [GeneratedRegex(@"^v?(\d+)\.0(?:\.0)?$")] private static partial Regex MajorTag();

    // ---------- the lighter side ----------

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "from", "with", "that", "this", "into", "when", "not", "are", "was", "were", "has", "have", "been", "its",
        "feat", "fix", "chore", "docs", "test", "tests", "refactor", "style", "perf", "build", "merge", "branch", "pull", "request",
        "add", "added", "adds", "update", "updated", "updates", "remove", "removed", "use", "used", "using", "make", "made", "set",
        "now", "all", "new", "can", "should", "will", "also", "but", "out", "more", "some", "via", "per", "instead", "after", "before",
        "master", "main", "origin", "remote", "tracking", "into", "https", "http", "com", "github", "signed", "off",
    };

    private void BuildFun()
    {
        var fun = _r.Fun;
        var humans = _people.Values.Where(p => !p.Who.IsBot).ToList();

        void Award(string title, string icon, PersonStat? p, string detail)
        {
            if (p is not null) fun.Awards.Add(new Award(title, p.Who.Name, detail, icon));
        }
        static int Own(PersonStat p) => p.Commits - p.Merges;
        var regulars = humans.Where(p => Own(p) >= 20).ToList();

        if (humans.Count > 0)
        {
            var captain = humans.MaxBy(p => p.Commits)!;
            Award("Captain", "helm", captain, $"{captain.Commits:N0} commits, {Pct(captain.Commits, _commits.Count):0}% of the log");
            var long_ = humans.MaxBy(p => p.Last - p.First)!;
            if ((long_.Last - long_.First).TotalDays >= 180) Award("Long-hauler", "anchor", long_, $"on board for {Humanize(long_.Last - long_.First)}");
            var carto = humans.MaxBy(p => p.Files.Count)!;
            if (carto.Files.Count >= 20) Award("Cartographer", "map", carto, $"has touched {carto.Files.Count:N0} different files");
            var fire = humans.MaxBy(p => p.Fixes)!;
            if (fire.Fixes >= 5) Award("Firefighter", "flame", fire, $"{fire.Fixes:N0} fixes landed");
            var janitor = humans.MaxBy(p => p.Deleted - p.Added)!;
            if (janitor.Deleted - janitor.Added >= 500) Award("Janitor", "broom", janitor, $"removed {janitor.Deleted - janitor.Added:N0} more lines than they added");
            var scribe = humans.MaxBy(p => p.Docs)!;
            if (scribe.Docs >= 5) Award("Scribe", "quill", scribe, $"{scribe.Docs:N0} documentation commits");
            var tester = humans.MaxBy(p => p.Tests)!;
            if (tester.Tests >= 5) Award("Test champion", "shield", tester, $"{tester.Tests:N0} commits devoted to tests");
            var sprint = humans.Select(p => (Person: p, Best: p.Days.Values.DefaultIfEmpty(0).Max())).MaxBy(x => x.Best);
            if (sprint.Best >= 8) Award("Sprinter", "bolt", sprint.Person, $"{sprint.Best} commits in a single day");
            var marathon = humans.Select(p => (Person: p, Streak: LongestStreak(p.Days.Keys))).MaxBy(x => x.Streak);
            if (marathon.Streak >= 5) Award("Marathoner", "flag", marathon.Person, $"committed {marathon.Streak} days in a row");
        }
        if (regulars.Count > 0)
        {
            var owl = regulars.MaxBy(p => Pct(p.OffHours, Own(p)))!;
            if (Pct(owl.OffHours, Own(owl)) >= 20) Award("Night watch", "moon", owl, $"{Pct(owl.OffHours, Own(owl)):0}% of commits between 22:00 and 06:00");
            var weekend = regulars.MaxBy(p => Pct(p.Weekend, Own(p)))!;
            if (Pct(weekend.Weekend, Own(weekend)) >= 20) Award("Weekend sailor", "sail", weekend, $"{Pct(weekend.Weekend, Own(weekend)):0}% of commits on a weekend");
            var words = regulars.Where(p => p.MessageScoreCount >= 20).MaxBy(p => p.MessageScoreSum / (double)p.MessageScoreCount);
            if (words is not null) Award("Wordsmith", "quill", words, $"commit messages score {words.MessageScoreSum / words.MessageScoreCount}/100 on average");
        }

        // Mood, words and emoji in commit subjects.
        var wordCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var emoji = new Dictionary<string, int>(StringComparer.Ordinal);
        var salty = new List<CommitInfo>();
        foreach (var c in _human)
        {
            var lower = c.Subject.ToLowerInvariant();
            if (Frustration().IsMatch(lower)) { fun.FrustratedCommits++; if (Profanity().IsMatch(lower) || lower.Contains("finally") || lower.Contains("ugh")) salty.Add(c); }
            if (Joy().IsMatch(lower)) fun.JoyfulCommits++;
            foreach (Match m in SubjectWord().Matches(lower))
                if (!StopWords.Contains(m.Value)) wordCounts[m.Value] = wordCounts.GetValueOrDefault(m.Value) + 1;
            foreach (var rune in c.Subject.EnumerateRunes())
                if (rune.Value is >= 0x1F300 and <= 0x1FAFF or >= 0x2600 and <= 0x27BF)
                    emoji[rune.ToString()] = emoji.GetValueOrDefault(rune.ToString()) + 1;
            foreach (Match m in Gitmoji().Matches(c.Subject))
                emoji[m.Value] = emoji.GetValueOrDefault(m.Value) + 1;
        }
        fun.SaltyExamples = salty.OrderByDescending(c => c.AuthorDate).Take(6)
            .Select(c => Profanity().Replace(Clip(c.Subject, 90), m => m.Value[0] + new string('*', m.Value.Length - 1))).ToList();
        fun.Words = wordCounts.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).Take(40).Select(kv => new WordPoint(kv.Key, kv.Value)).ToList();
        fun.Emoji = emoji.OrderByDescending(kv => kv.Value).Take(8).Select(kv => new WordPoint(kv.Key, kv.Value)).ToList();

        // Records.
        void Record(string label, string value, string detail) => fun.Records.Add(new RecordPoint(label, value, detail));
        if (_human.Count > 0)
        {
            var wordy = _commits.MaxBy(c => c.BodyLength)!;
            if (wordy.BodyLength >= 200) Record("Longest commit message", $"{wordy.BodyLength:N0} characters", $"“{Clip(wordy.Subject, 70)}” · {wordy.Short}");
            var wide = _human.MaxBy(c => c.Files.Length)!;
            Record("Most files in one commit", $"{wide.Files.Length:N0} files", $"“{Clip(wide.Subject, 70)}” · {wide.Short}");
            var hour = Enumerable.Range(0, 24).MaxBy(h => _r.Activity.PunchCard.Sum(day => day[h]));
            Record("Favourite hour", $"{hour:00}:00", "the hour of the day (author's local time) with the most commits");
            string[] names = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
            var dayIdx = Enumerable.Range(0, 7).MaxBy(d => _r.Activity.PunchCard[d].Sum());
            Record("Favourite weekday", names[dayIdx], $"{Pct(_r.Activity.PunchCard[dayIdx].Sum(), _human.Count):0}% of all commits");
            var friday = _human.Count(c => Weekday(c.AuthorDate) == 4 && c.AuthorDate.Hour >= 16);
            if (friday > 0) Record("Friday-evening commits", $"{friday:N0}", "pushed after 16:00 on a Friday. Brave.");
        }
        var oldest = _head.Files.Where(f => _files.ContainsKey(f.Path)).MinBy(f => _files[f.Path].First);
        if (oldest is not null) Record("Oldest surviving file", Clip(oldest.Path, 48), $"here since {_files[oldest.Path].First:yyyy-MM-dd}");
        var rewritten = _head.Files.Where(f => _files.ContainsKey(f.Path) && f.Kind is not FileKind.Generated).MaxBy(f => _files[f.Path].Commits);
        if (rewritten is not null) Record("Most rewritten file", Clip(rewritten.Path, 48), $"changed in {_files[rewritten.Path].Commits:N0} commits");
        if (_r.Activity.LongestStreakDays >= 3) Record("Longest daily streak", $"{_r.Activity.LongestStreakDays} days", $"{_r.Activity.StreakFrom} to {_r.Activity.StreakTo}");

        // Fingerprint: the life of the repo cut into 48 slices, each scored 0–9 by its share of the busiest slice.
        const int Slices = 48;
        var slices = new int[Slices];
        var span = Math.Max(1, (_last - _first).TotalSeconds);
        foreach (var c in _commits)
        {
            var at = Math.Clamp((c.AuthorDate - _first).TotalSeconds / span, 0, 1);
            slices[Math.Min(Slices - 1, (int)(at * Slices))]++;
        }
        var peak = Math.Max(1, slices.Max());
        fun.Fingerprint = slices.Select(v => v == 0 ? 0 : Math.Max(1, (int)Math.Round(9.0 * v / peak))).ToArray();
    }

    private static int LongestStreak(IEnumerable<string> days)
    {
        var sorted = days.Select(ParseDay).OrderBy(d => d).ToList();
        int best = sorted.Count > 0 ? 1 : 0, run = 1;
        for (var i = 1; i < sorted.Count; i++)
        {
            run = (sorted[i] - sorted[i - 1]).TotalDays == 1 ? run + 1 : 1;
            if (run > best) best = run;
        }
        return best;
    }

    [GeneratedRegex(@"(?<![\w\-])(ugh+|argh+|damn|dammit|wtf|fuck\w*|shit\w*|crap|stupid|hate|sucks?|finally|oops|whoops|sorry|horrible|ugly|nightmare|please work|pls|facepalm|sigh|grr+)(?![\w\-])")]
    private static partial Regex Frustration();
    [GeneratedRegex(@"(?<![\w\-])(fuck\w*|shit\w*|crap|damn|dammit|wtf)(?![\w\-])", RegexOptions.IgnoreCase)]
    private static partial Regex Profanity();
    [GeneratedRegex(@"\b(yay|awesome|hooray|woo+hoo+|nice|great|love|loving|finally works|it works|🎉|✨|🚀)\b|🎉|✨|🚀")]
    private static partial Regex Joy();
    [GeneratedRegex(@"[a-z][a-z0-9\-]{2,24}")]
    private static partial Regex SubjectWord();
    // Only where gitmoji puts it, at the start of the subject: ":memo: update docs". Elsewhere ":file:`x`" is a docs role.
    [GeneratedRegex(@"^\s*:[a-z0-9_+\-]{2,30}:(?!`)")]
    private static partial Regex Gitmoji();
}
