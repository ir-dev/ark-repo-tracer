using System.Globalization;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Analysis;

/// <summary>Everything the three passes gathered, plus what the hosting provider said.</summary>
public sealed record TraceInputs(
    RepoRef Repo,
    AccessProbe Probe,
    RepoHistory History,
    PatchFindings Patches,
    HeadSnapshot Head,
    CiSignals? Ci,
    DateTimeOffset Now);

/// <summary>What the tracer remembers about one path across its whole life, following renames.</summary>
internal sealed class FileStat
{
    public string Path = "";
    public int Commits;
    public long Added, Deleted;
    public DateTimeOffset First, Last;
    public Identity? Creator;
    public readonly Dictionary<Identity, int> Touches = [];
    public int FixCommits;
    public long WindowAdded;
    public long AiAdded;       // lines added by commits that declare an AI agent
    public int AiCommits;
}

/// <summary>Turns the raw history into the report. Pure computation: no git, no network, no clock but the one passed in.</summary>
public sealed partial class ReportBuilder
{
    private readonly TraceInputs _in;
    private readonly RepoHistory _h;
    private readonly HeadSnapshot _head;
    private readonly DateTimeOffset _now;
    private readonly List<CommitInfo> _commits;
    private readonly List<CommitInfo> _work;          // non-merge commits
    private readonly List<CommitInfo> _human;         // non-merge commits by people
    private readonly List<CommitInfo> _mainline = []; // the first-parent chain of the default branch: what "landed"
    private readonly Dictionary<string, FileStat> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Rework, long Added)> _reworkByQuarter = new(StringComparer.Ordinal);
    private readonly Dictionary<Identity, PersonStat> _people = [];
    private readonly DateTimeOffset _first;
    private readonly DateTimeOffset _last;
    private readonly TraceReport _r = new();

    public ReportBuilder(TraceInputs inputs)
    {
        _in = inputs;
        _h = inputs.History;
        _head = inputs.Head;
        _now = inputs.Now;
        _commits = _h.Commits;
        _work = _commits.Where(c => !c.IsMerge).ToList();
        _human = _work.Where(c => !c.Who.IsBot).ToList();
        _first = _commits.Min(c => c.AuthorDate);
        _last = _commits.Max(c => c.AuthorDate);
        if (_last > _now) _last = _commits.Where(c => c.AuthorDate <= _now).Select(c => c.AuthorDate).DefaultIfEmpty(_now).Max();
        for (var c = _h.BySha.GetValueOrDefault(_h.HeadSha); c is not null; c = c.Parents.Length == 0 ? null : _h.BySha.GetValueOrDefault(c.Parents[0]))
            _mainline.Add(c);
        WalkFiles();
    }

    public TraceReport Build()
    {
        BuildRepo();
        BuildOverview();
        BuildActivity();
        BuildPeople();
        BuildCode();
        BuildQuality();
        BuildReliability();
        BuildSecurity();
        BuildHygiene();
        BuildAi();
        BuildStory();
        BuildFun();
        BuildScore();
        BuildRecommendations();
        return _r;
    }

    // ---------- shared helpers ----------

    internal static string Month(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    internal static string Quarter(DateTimeOffset d) => $"{d.UtcDateTime.Year}-Q{(d.UtcDateTime.Month - 1) / 3 + 1}";
    internal static string Day(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static double Pct(double part, double whole) => whole <= 0 ? 0 : Math.Round(100.0 * part / whole, 1);
    internal static int Weekday(DateTimeOffset d) => ((int)d.DayOfWeek + 6) % 7;   // Monday = 0

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return 0;
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    internal static double Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static IEnumerable<string> MonthsBetween(DateTimeOffset from, DateTimeOffset to)
    {
        var m = new DateTime(from.UtcDateTime.Year, from.UtcDateTime.Month, 1);
        var end = new DateTime(to.UtcDateTime.Year, to.UtcDateTime.Month, 1);
        for (var guard = 0; m <= end && guard < 1200; m = m.AddMonths(1), guard++)
            yield return m.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    }

    private static IEnumerable<string> QuartersBetween(DateTimeOffset from, DateTimeOffset to, int keepLast)
    {
        var all = new List<string>();
        var m = new DateTime(from.UtcDateTime.Year, (from.UtcDateTime.Month - 1) / 3 * 3 + 1, 1);
        for (var guard = 0; m <= to.UtcDateTime && guard < 400; m = m.AddMonths(3), guard++)
            all.Add($"{m.Year}-Q{(m.Month - 1) / 3 + 1}");
        return all.Count > keepLast ? all.Skip(all.Count - keepLast) : all;
    }

    /// <summary>Lines of a commit that a person plausibly wrote: generated files, lockfiles and binaries left out.</summary>
    private static long EffectiveLines(CommitInfo c)
    {
        long n = 0;
        foreach (var f in c.Files)
            if (!f.Binary && !PathClassifier.IsGenerated(f.Path)) n += f.Added + f.Deleted;
        return n;
    }

    private CommitPoint Point(CommitInfo c) =>
        new(c.Short, Clip(c.Subject, 110), c.Who.Name, c.AuthorDate, c.Files.Length, EffectiveLines(c));

    internal static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    // ---------- the per-file walk (ownership, churn, rework) ----------

    private void WalkFiles()
    {
        foreach (var c in _work)
        {
            var quarter = Quarter(c.AuthorDate);
            long rework = 0, added = 0;
            foreach (var f in c.Files)
            {
                if (f.OldPath is not null && _files.Remove(f.OldPath, out var moved) && !_files.ContainsKey(f.Path))
                {
                    moved.Path = f.Path;
                    _files[f.Path] = moved;
                }
                if (!_files.TryGetValue(f.Path, out var stat))
                    _files[f.Path] = stat = new FileStat { Path = f.Path, First = c.AuthorDate, Creator = c.Who };

                // Rework: lines deleted from a file within three weeks of lines being added to it.
                if (!f.Binary && !PathClassifier.IsGenerated(f.Path))
                {
                    if (stat.Commits > 0 && (c.AuthorDate - stat.Last).TotalDays > 21) stat.WindowAdded = 0;
                    var redo = Math.Min(f.Deleted, stat.WindowAdded);
                    rework += redo;
                    added += f.Added;
                    stat.WindowAdded = stat.WindowAdded - redo + f.Added;
                }

                stat.Commits++;
                stat.Added += f.Added;
                stat.Deleted += f.Deleted;
                if (c.AuthorDate > stat.Last) stat.Last = c.AuthorDate;
                stat.Touches[c.Who] = stat.Touches.GetValueOrDefault(c.Who) + 1;
                if (c.Type == "fix") stat.FixCommits++;
                if (c.Ai is not null) { stat.AiAdded += f.Added; stat.AiCommits++; }
            }
            if (added > 0 || rework > 0)
            {
                var q = _reworkByQuarter.GetValueOrDefault(quarter);
                _reworkByQuarter[quarter] = (q.Rework + rework, q.Added + added);
            }
        }
    }

    // ---------- repo + overview ----------

    private void BuildRepo()
    {
        var meta = _in.Probe.Meta;
        _r.Repo = new RepoSummary
        {
            Name = _in.Repo.DisplayName,
            Provider = _in.Repo.ProviderName,
            Host = _in.Repo.Host,
            WebUrl = _in.Repo.WebUrl,
            Description = meta?.Description,
            IsPrivate = meta?.IsPrivate ?? _in.Probe.State == AccessState.Authorized,
            DefaultBranch = _h.DefaultBranch,
            HeadSha = _h.HeadSha,
            Stars = meta?.Stars,
            Forks = meta?.Forks,
            OpenIssues = meta?.OpenIssues,
            License = meta?.License is "NOASSERTION" ? null : meta?.License,
            IsFork = meta?.IsFork ?? false,
            IsArchived = meta?.IsArchived ?? false,
            CreatedAt = meta?.CreatedAt,
            Topics = meta?.Topics ?? [],
        };
    }

    private void BuildOverview()
    {
        var humans = _h.People.Count(p => !p.IsBot);
        _r.Overview = new Overview
        {
            Commits = _commits.Count,
            CommitsOnDefaultBranch = _commits.Count(c => c.OnDefault),
            MergeCommits = _commits.Count(c => c.IsMerge),
            Contributors = humans,
            Bots = _h.People.Count - humans,
            FirstCommit = _first,
            LastCommit = _last,
            AgeDays = Math.Max(1, (int)(_last - _first).TotalDays),
            ActiveDays = _commits.Select(c => Day(c.AuthorDate)).Distinct().Count(),
            Files = _head.Files.Count,
            Lines = _head.Files.Where(f => f.Lines > 0).Sum(f => (long)f.Lines),
            Bytes = _head.Files.Sum(f => f.Size),
            Branches = _h.Branches.Count,
            Tags = _h.Tags.Count,
            LinesAdded = _work.Sum(c => c.Added),
            LinesDeleted = _work.Sum(c => c.Deleted),
            PackSizeKb = _h.PackSizeKb,
            Commits30 = _commits.Count(c => (_now - c.AuthorDate).TotalDays <= 30),
            Commits90 = _commits.Count(c => (_now - c.AuthorDate).TotalDays <= 90),
            Commits365 = _commits.Count(c => (_now - c.AuthorDate).TotalDays <= 365),
            ActivePeople90 = _human.Where(c => (_now - c.AuthorDate).TotalDays <= 90).Select(c => c.Who).Distinct().Count(),
        };
    }

    // ---------- activity ----------

    private void BuildActivity()
    {
        var a = _r.Activity;

        var byMonth = _commits.GroupBy(c => Month(c.AuthorDate)).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var m in MonthsBetween(_first, _last))
        {
            if (byMonth.TryGetValue(m, out var list))
                a.Monthly.Add(new MonthPoint(m, list.Count, list.Where(c => !c.IsMerge).Sum(c => c.Added),
                    list.Where(c => !c.IsMerge).Sum(c => c.Deleted), list.Select(c => c.Who).Distinct().Count()));
            else a.Monthly.Add(new MonthPoint(m, 0, 0, 0, 0));
        }

        a.Yearly = _commits.GroupBy(c => c.AuthorDate.UtcDateTime.Year).OrderBy(g => g.Key)
            .Select(g => new YearPoint(g.Key, g.Count(), g.Where(c => !c.Who.IsBot).Select(c => c.Who).Distinct().Count(),
                g.Where(c => !c.IsMerge).Sum(c => c.Added), g.Where(c => !c.IsMerge).Sum(c => c.Deleted))).ToList();

        a.PunchCard = Enumerable.Range(0, 7).Select(_ => new int[24]).ToArray();
        int weekend = 0, offHours = 0;
        foreach (var c in _human)
        {
            var wd = Weekday(c.AuthorDate);
            a.PunchCard[wd][c.AuthorDate.Hour]++;
            if (wd >= 5) weekend++;
            if (c.AuthorDate.Hour is < 6 or >= 22) offHours++;
        }
        a.WeekendPct = Pct(weekend, _human.Count);
        a.OffHoursPct = Pct(offHours, _human.Count);

        // The last 53 weeks of activity, as whole weeks starting on a Monday.
        var perDay = _commits.GroupBy(c => c.AuthorDate.UtcDateTime.Date).ToDictionary(g => g.Key, g => g.Count());
        var end = _last.UtcDateTime.Date;
        var start = end.AddDays(-(7 * 52 + Weekday(new DateTimeOffset(end, TimeSpan.Zero))));
        for (var d = start; d <= end; d = d.AddDays(1))
            a.Calendar.Add(new DayPoint(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), perDay.GetValueOrDefault(d)));

        var days = perDay.Keys.OrderBy(d => d).ToList();
        int streak = 1, bestStreak = 1, bestEnd = 0, bestGap = 0, gapAt = 0;
        for (var i = 1; i < days.Count; i++)
        {
            var delta = (int)(days[i] - days[i - 1]).TotalDays;
            streak = delta == 1 ? streak + 1 : 1;
            if (streak > bestStreak) { bestStreak = streak; bestEnd = i; }
            if (delta - 1 > bestGap) { bestGap = delta - 1; gapAt = i; }
        }
        a.LongestStreakDays = days.Count == 0 ? 0 : bestStreak;
        if (days.Count > 0)
        {
            a.StreakFrom = days[bestEnd - bestStreak + 1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            a.StreakTo = days[bestEnd].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        a.LongestGapDays = bestGap;
        if (bestGap > 0)
        {
            a.GapFrom = days[gapAt - 1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            a.GapTo = days[gapAt].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        if (perDay.Count > 0)
        {
            var busiest = perDay.MaxBy(kv => kv.Value);
            a.BusiestDay = busiest.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            a.BusiestDayCommits = busiest.Value;
        }
        a.CommitsPerActiveDay = Math.Round(_commits.Count / (double)Math.Max(1, perDay.Count), 1);

        a.Last6Months = _commits.Count(c => (_now - c.AuthorDate).TotalDays is >= 0 and <= 182);
        a.Prev6Months = _commits.Count(c => (_now - c.AuthorDate).TotalDays is > 182 and <= 365);
        a.TrendPct = a.Prev6Months == 0 ? (a.Last6Months > 0 ? 100 : 0) : Math.Round(100.0 * (a.Last6Months - a.Prev6Months) / a.Prev6Months, 0);
        a.DaysSinceLastCommit = Math.Max(0, (int)(_now - _last).TotalDays);

        a.TimeZones = _human.GroupBy(c => c.AuthorDate.Offset)
            .Select(g => new { g.Key, Commits = g.Count(), People = g.Select(c => c.Who).Distinct().Count() })
            .OrderBy(z => z.Key)
            .Select(z => new ZonePoint(FormatOffset(z.Key), z.Commits, z.People)).ToList();

        BuildReleases(a.Releases);
    }

    internal static string FormatOffset(TimeSpan offset) =>
        $"UTC{(offset < TimeSpan.Zero ? "−" : "+")}{Math.Abs(offset.Hours):00}:{Math.Abs(offset.Minutes):00}";

    private void BuildReleases(ReleaseCadence rel)
    {
        var tags = _h.Tags.OrderBy(t => t.Date).ToList();
        rel.Tags = tags.Count;
        if (tags.Count == 0)
        {
            rel.UnreleasedCommits = 0;
            return;
        }
        rel.SemverPct = Pct(tags.Count(t => SemverTag().IsMatch(t.Name)), tags.Count);

        // Collapse tags cut on the same commit or within the hour (v1.2.3 + latest + docker-1.2.3 are one release).
        var releases = new List<TagRef>();
        foreach (var t in tags)
            if (releases.Count == 0 || (t.Date - releases[^1].Date).TotalHours > 1) releases.Add(t);

        var gaps = new List<double>();
        var dates = _commits.Where(c => c.OnDefault).Select(c => c.CommitDate).OrderBy(d => d).ToList();
        int Between(DateTimeOffset from, DateTimeOffset to)
        {
            var lo = dates.BinarySearch(from);
            var hi = dates.BinarySearch(to);
            if (lo < 0) lo = ~lo;
            if (hi < 0) hi = ~hi;
            return Math.Max(0, hi - lo);
        }
        var points = new List<ReleasePoint>();
        for (var i = 0; i < releases.Count; i++)
        {
            int? daysSince = null, commitsSince = null;
            if (i > 0)
            {
                var gap = (releases[i].Date - releases[i - 1].Date).TotalDays;
                gaps.Add(gap);
                daysSince = (int)Math.Round(gap);
                commitsSince = Between(releases[i - 1].Date, releases[i].Date);
            }
            points.Add(new ReleasePoint(releases[i].Name, releases[i].Date, daysSince, commitsSince));
        }
        rel.Recent = points.TakeLast(14).Reverse().ToList();
        rel.MedianDaysBetween = gaps.Count == 0 ? null : Math.Round(Median(gaps), 1);
        rel.DaysSinceLast = Math.Max(0, (int)(_now - releases[^1].Date).TotalDays);
        rel.UnreleasedCommits = Between(releases[^1].Date, DateTimeOffset.MaxValue);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:[A-Za-z][\w.\-/@]*[\-/@])?v?\d+\.\d+\.\d+(?:[\-+][\w.\-+]+)?$")]
    private static partial System.Text.RegularExpressions.Regex SemverTag();
}

/// <summary>One person's totals, gathered once and read by several sections.</summary>
internal sealed class PersonStat
{
    public Identity Who = null!;
    public int Commits, Fixes, Docs, Tests, Merges, Weekend, OffHours;
    public long Added, Deleted;
    public DateTimeOffset First = DateTimeOffset.MaxValue, Last = DateTimeOffset.MinValue;
    public readonly HashSet<string> Files = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Days = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Areas = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Languages = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Months = new(StringComparer.Ordinal);
    public readonly Dictionary<TimeSpan, int> Offsets = [];
    public readonly List<double> Sizes = [];
    public long MessageScoreSum;
    public int MessageScoreCount;
    public int OwnedFiles;
    public int AiCommits;
}
