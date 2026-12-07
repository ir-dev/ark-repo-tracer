using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;

namespace ArkRepoTracer.Services;

/// <summary>
/// The values one look gives the lexicon's variables (see <see cref="LexiconVariable"/>), so a recommendation names this
/// account's repository, artifacts, package and dates instead of speaking in general. Each is drawn only from what the
/// look measured; a variable the look does not know, or found none of, is left out, and the words read the lexicon's
/// own wording for it instead. Every value is plain text, HTML-encoded wherever it is shown.
/// <para>Pure: it reads the look and asks nobody anything. Like the advice it fills, it is never stored.</para>
/// </summary>
public static class UsageVariables
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Every variable this app can fill. The lexicon may declare only these (its integrity check says so).</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "owner", "account_kind", "repo", "reset_date", "days_left",
        "plan", "included_storage",
        "storage_average", "storage_held", "artifacts_share", "packages_share", "used_up_date",
        "top_artifact_repo", "top_artifact_repo_share", "top_package_repo", "top_package_repo_share",
        "artifact_retention", "largest_artifact", "leftover_artifact", "leftover_artifact_until", "expiring_week",
        "top_package", "top_package_versions", "top_package_oldest", "public_repo_package",
    };

    /// <summary>A name pattern or package name longer than this is cut short, so one long name never swamps a sentence.</summary>
    public const int MaxName = 60;

    /// <summary>The values this look gives, by variable id. A variable it does not know is absent.</summary>
    public static IReadOnlyDictionary<string, string> For(UsageReading r)
    {
        var s = r.Snapshot;
        var f = s.Facts;
        var at = s.At.ToUniversalTime();
        var t = r.Targets;
        var v = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["owner"] = "@" + f.Owner,
            ["account_kind"] = f.OwnerIsOrg ? "organization" : "personal account",
            ["repo"] = f.FullName,
            ["reset_date"] = Day(r.MonthEnd, at),
            ["days_left"] = Fmt.Count(r.DaysLeft, "day"),
        };

        // The plan: as GitHub named it, or as picked on the page (PlanName says which).
        if (r.Plan is { } plan)
        {
            v["plan"] = r.PlanName;
            v["included_storage"] = UsageReading.Mb(plan.SharedStorageMb);
        }

        // The bill: the shared storage meter, and which repositories hold it.
        var x = r.HealthInputsWithPackages();
        if (x.SharedStorageGb is { } average && x.PackagesStorageGb is { } packagesGb)
        {
            v["storage_average"] = UsageReading.Gb(average);
            if (average > 0)
            {
                var packagesShare = Math.Clamp(packagesGb / average, 0, 1);
                v["artifacts_share"] = Pct(1 - packagesShare);
                v["packages_share"] = Pct(packagesShare);
            }
            // The day the month's average uses up what the plan includes, when that is still ahead and before the month ends.
            if (x.SharedStorageIncludedGb is { } included && included > 0 && average > 0)
            {
                var usedUp = r.MonthStart + TimeSpan.FromHours(included * r.HoursInMonth / average);
                if (usedUp > s.At && usedUp < r.MonthEnd) v["used_up_date"] = Day(usedUp, at);
            }
        }
        if (r.HeldNow is { } held) v["storage_held"] = UsageReading.Gb(held.ActionsGb + held.PackagesGb);
        if (t.TopArtifactRepo is { } ta)
        {
            v["top_artifact_repo"] = ta.Name;
            v["top_artifact_repo_share"] = Pct(ta.Share);
        }
        if (t.TopPackageRepo is { } tp)
        {
            v["top_package_repo"] = tp.Name;
            v["top_package_repo_share"] = Pct(tp.Share);
        }

        // The artifacts of the repository holding the most artifact storage, when they were read.
        if (t.TopArtifactRepoRead is { } top)
        {
            if (top.Retention is { } kept) v["artifact_retention"] = Fmt.Count(kept.Days, "day");
            else if (top.Artifacts.RetentionDays is { } told) v["artifact_retention"] = "about " + Fmt.Count((long)Math.Round(told), "day");

            var live = top.Artifacts.Groups.Where(g => g.Live > 0).ToList();
            var largest = live.OrderByDescending(g => g.ByteDaysLeft).ThenByDescending(g => g.LiveBytes).ThenBy(g => g.Pattern, StringComparer.Ordinal).FirstOrDefault();
            if (largest is not null)
                v["largest_artifact"] = $"{Name(largest.Pattern)} ({Fmt.Bytes(largest.LiveBytes)} in {Fmt.Count(largest.Live, "artifact")})";
            // A leftover other than the largest, so one name is never given twice.
            var since = at.AddDays(-PlanUsageService.RecentDays);
            var leftover = live.Where(g => g != largest && g.NewestUpload is { } n && n < since)
                .OrderByDescending(g => g.LiveBytes).ThenBy(g => g.Pattern, StringComparer.Ordinal).FirstOrDefault();
            if (leftover is not null)
            {
                v["leftover_artifact"] = $"{Name(leftover.Pattern)} ({Fmt.Bytes(leftover.LiveBytes)})";
                if (leftover.LastExpiry is { } until) v["leftover_artifact_until"] = Day(until, at);
            }
        }
        if (t.ArtifactRepos.Any(a => a.Counts))
        {
            var soon = t.Expiry.In7Days;
            v["expiring_week"] = soon > 0 ? Fmt.Bytes(soon) : "nothing";
        }

        // The packages.
        if (t.TopPackage is { } p)
        {
            v["top_package"] = Name(p.Name);
            v["top_package_versions"] = Fmt.Count(p.VersionCount, "version");
            // The oldest version is told only when every version was read: the newest hundred alone would say too late a day.
            if (p.Versions is { Truncated: false, Oldest: { } oldest }) v["top_package_oldest"] = Day(oldest, at, year: true);
        }
        // As the lexicon's pkg-private-in-public-repo reads it: Maven and Gradle follow their repository's visibility.
        if (s.Packages?.Packages.FirstOrDefault(q => q.Private && q.RepositoryPublic == true && q.Type != "maven") is { } pub)
            v["public_repo_package"] = Name(pub.Name);
        return v;
    }

    private static string Pct(double f) => (f * 100).ToString("0", Inv) + "%";

    /// <summary>A day as the advice says it: 3 March, with the year when it is not the look's own.</summary>
    private static string Day(DateTimeOffset d, DateTimeOffset at, bool year = false) =>
        d.UtcDateTime.ToString(year || d.UtcDateTime.Year != at.UtcDateTime.Year ? "d MMMM yyyy" : "d MMMM", Inv);

    private static string Name(string name) => name.Length <= MaxName ? name : name[..(MaxName - 1)] + "…";
}

/// <summary>
/// A recommendation's words for one look: each variable filled in from the look's values, or, where the look does not
/// know it, the lexicon's own wording for it. As written (on the lexicon's page) each variable stays visible, marked.
/// </summary>
public sealed class AdviceText
{
    private static readonly IReadOnlyDictionary<string, string> NoValues = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Values { get; }
    public IReadOnlyDictionary<string, LexiconVariable> Variables { get; }
    /// <summary>Show each variable as written, marked, instead of filling it in.</summary>
    public bool AsWritten { get; }

    public AdviceText(IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, LexiconVariable> variables, bool asWritten = false)
    {
        Values = values;
        Variables = variables;
        AsWritten = asWritten;
    }

    /// <summary>The words as the lexicon writes them, each variable marked with what it stands for.</summary>
    public static AdviceText Written(IReadOnlyDictionary<string, LexiconVariable> variables) => new(NoValues, variables, asWritten: true);

    /// <summary>Nothing to fill in with: every variable reads the lexicon's own wording.</summary>
    public static readonly AdviceText None = new(NoValues, new Dictionary<string, LexiconVariable>());

    /// <summary>One stretch of words, between backticks or not, as HTML: a value filled in is marked as this look's own.</summary>
    internal string Html(string part, bool code)
    {
        var html = new StringBuilder(part.Length + 32);
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in UsageLexicon.Variable().Matches(part))
        {
            html.Append(HtmlEncoder.Default.Encode(part[at..m.Index]));
            var id = m.Groups[1].Value;
            var known = Variables.TryGetValue(id, out var variable);
            if (AsWritten)
                html.Append("<span class=\"var\" title=\"").Append(HtmlEncoder.Default.Encode(known ? $"{variable!.Means} Otherwise: “{variable.Otherwise}”" : "not declared"))
                    .Append("\">").Append(HtmlEncoder.Default.Encode(m.Value)).Append("</span>");
            else if (Values.TryGetValue(id, out var value))
                html.Append(code ? HtmlEncoder.Default.Encode(value) : $"<span class=\"yours\" title=\"From this look\">{HtmlEncoder.Default.Encode(value)}</span>");
            else
                html.Append(HtmlEncoder.Default.Encode(known ? variable!.Otherwise : m.Value));
            at = m.Index + m.Length;
        }
        html.Append(HtmlEncoder.Default.Encode(part[at..]));
        return html.ToString();
    }

    /// <summary>The words as plain text, filled in the same way: for the record.</summary>
    public string Plain(string text) => UsageLexicon.Variable().Replace(text, m =>
        AsWritten ? m.Value
        : Values.TryGetValue(m.Groups[1].Value, out var value) ? value
        : Variables.TryGetValue(m.Groups[1].Value, out var variable) ? variable.Otherwise
        : m.Value);

    /// <summary>The variables some words use, each once, in the order they first appear.</summary>
    public static IReadOnlyList<string> Used(IEnumerable<string> texts) =>
        texts.SelectMany(t => UsageLexicon.Variable().Matches(t).Select(m => m.Groups[1].Value)).Distinct(StringComparer.Ordinal).ToList();
}
