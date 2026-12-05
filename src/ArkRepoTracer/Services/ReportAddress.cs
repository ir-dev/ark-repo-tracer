using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>What an address under a repository's folder asks for.</summary>
/// <param name="RepoKey">The repository's folder: <c>github/owner/repo</c>.</param>
/// <param name="Stamp">The report's folder, when the address names one.</param>
/// <param name="File">
/// Empty for the folder itself, otherwise <c>ark-badge.svg</c>, <c>ark-badge.js</c>, <c>report.html</c>,
/// <c>report.json</c>, <c>report.md</c>, <c>fix.md</c>, <c>fix/{key}.md</c> or <c>delete</c>.
/// </param>
public sealed record ReportTarget(string RepoKey, string? Stamp, string File);

/// <summary>
/// Where a repository's reports live, the same on disk and in the address bar:
/// <c>github/owner/repo/report/20261205-143015-12345/report.html</c>, with the badge beside the report folders at
/// <c>github/owner/repo/ark-badge.svg</c>. A repository that needed a credential never gets an address made of
/// its name: it lives under <c>private/{128 random bits}</c>, so its address stays the only key to it.
/// </summary>
public static partial class ReportAddress
{
    public const string PrivateRoot = "private";

    /// <summary>The first segment of every report address, as a route constraint.</summary>
    public const string RootPattern = "^(github|gitlab|bitbucket|azure|gist|git|local|private)$";

    /// <summary>UTC, down to five decimals of a second (10 microseconds). Sorts by time, and is safe in a path on every system.</summary>
    public const string StampFormat = "yyyyMMdd-HHmmss-fffff";

    public const string BadgeSvg = "ark-badge.svg", BadgeJs = "ark-badge.js", ReportHtml = "report.html";

    /// <summary>
    /// Where a badge is shown under a key of its own: <c>/badge/{128 random bits}/ark-badge.svg</c>. Nothing
    /// else lives there, and nothing there leads to a report.
    /// </summary>
    public const string BadgeRoot = "badge";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---------- the repository's folder ----------

    public static string RepoKey(RepoRef repo) => RepoKey(repo.ProviderName, repo.Host, repo.Path);

    /// <summary>
    /// The well-known hosts get a short root (<c>github/owner/repo</c>); any other host is named in the key
    /// (<c>git/code.example.org/team/repo</c>), so two forges can never share a folder.
    /// </summary>
    public static string RepoKey(string providerName, string host, string path)
    {
        var root = (providerName, host.ToLowerInvariant()) switch
        {
            ("GitHub", "github.com") => "github",
            ("GitHub Gist", _) => "gist",
            ("GitLab", "gitlab.com") => "gitlab",
            ("Bitbucket", "bitbucket.org") => "bitbucket",
            ("Azure DevOps", "dev.azure.com") => "azure",
            ("Local repository", _) => "local",
            _ => "git",
        };
        var raw = (root == "git" ? host + "/" + path : path).Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (raw.Count == 0) raw.Add("repository");
        // A path deeper than any forge makes is folded into its last segment rather than refused.
        if (raw.Count > MaxSegments - 1) raw = [.. raw.Take(MaxSegments - 2), string.Join("/", raw.Skip(MaxSegments - 2))];
        return root + "/" + string.Join("/", raw.Select(Segment));
    }

    /// <summary>The folder of a repository that was read with a credential: named by a random key, never by the repository.</summary>
    public static string PrivateKey(string id) =>
        ReportStore.IsValidId(id) ? PrivateRoot + "/" + id : throw new ArgumentException("A private key is 32 hex characters.");

    public static bool IsPrivateKey(string repoKey) => repoKey.StartsWith(PrivateRoot + "/", StringComparison.Ordinal);

    private const int MaxSegments = 12;

    /// <summary>Only a key this class could have made reaches the disk.</summary>
    public static bool IsRepoKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 600) return false;
        var segments = key.Split('/');
        if (segments.Length < 2 || segments.Length > MaxSegments || !Root().IsMatch(segments[0])) return false;
        if (segments[0] == PrivateRoot) return segments.Length == 2 && ReportStore.IsValidId(segments[1]);
        return segments.Skip(1).All(s => SafeSegment().IsMatch(s) && s is not ("." or "..") && !s.EndsWith('.') && !Reserved().IsMatch(s));
    }

    /// <summary>
    /// One folder name: lower case, and only letters, digits, dot, dash and underscore. A name that had to be
    /// changed to fit carries a short hash of the original, so two different names never meet in one folder.
    /// </summary>
    internal static string Segment(string raw)
    {
        var lower = raw.Trim().ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        foreach (var c in lower) sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-');
        var text = sb.ToString();
        var exact = text == lower && text.Length is > 0 and <= 80 && text is not ("." or "..") && !text.EndsWith('.') && !Reserved().IsMatch(text);
        if (exact) return text;
        var kept = (text.Length > 60 ? text[..60] : text).Trim('.', '-');
        // "nul.txt-1a2b3c4d" would still be the NUL device to Windows: the name is what it reads, up to the first dot.
        if (Reserved().IsMatch(kept)) kept = "_" + kept;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lower)), 0, 4).ToLowerInvariant();
        return kept.Length == 0 ? hash : kept + "-" + hash;
    }

    // ---------- the report's folder ----------

    /// <summary>The moment a report is filed under: the time it was made, cut to what the stamp can show.</summary>
    public static DateTimeOffset Truncate(DateTimeOffset at) => new(at.UtcTicks - at.UtcTicks % StampTicks, TimeSpan.Zero);

    /// <summary>The smallest step between two stamps: 10 microseconds.</summary>
    public const long StampTicks = 100;

    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString(StampFormat, Inv);

    public static bool IsStamp(string? stamp) => stamp is not null && StampPattern().IsMatch(stamp) &&
        DateTime.TryParseExact(stamp, StampFormat, Inv, DateTimeStyles.AssumeUniversal, out _);

    public static string Folder(string repoKey, string stamp) => $"{repoKey}/report/{stamp}";

    // ---------- reading an address ----------

    /// <summary>
    /// Reads the path of a request. Letter case is not significant, as it is not on the hosts the names come
    /// from. Null when the path is not one this class could have written.
    /// </summary>
    public static ReportTarget? Parse(string? root, string? rest)
    {
        var path = $"{root}/{rest}".Trim('/').ToLowerInvariant();
        if (path.Length > 800) return null;

        ReportTarget target;
        if (ReportPath().Match(path) is { Success: true } m)
            target = new ReportTarget(m.Groups["repo"].Value, m.Groups["stamp"].Value, m.Groups["file"].Value);
        else if (path.EndsWith("/" + BadgeSvg, StringComparison.Ordinal))
            target = new ReportTarget(path[..^(BadgeSvg.Length + 1)], null, BadgeSvg);
        else if (path.EndsWith("/" + BadgeJs, StringComparison.Ordinal))
            target = new ReportTarget(path[..^(BadgeJs.Length + 1)], null, BadgeJs);
        else
            target = new ReportTarget(path, null, "");

        return IsRepoKey(target.RepoKey) && (target.Stamp is null || IsStamp(target.Stamp)) ? target : null;
    }

    [GeneratedRegex(RootPattern)] private static partial Regex Root();
    [GeneratedRegex("^[a-z0-9._-]{1,100}$")] private static partial Regex SafeSegment();
    [GeneratedRegex(@"^\d{8}-\d{6}-\d{5}$")] private static partial Regex StampPattern();

    // Names Windows will not make a folder of, with or without an extension.
    [GeneratedRegex(@"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?$")] private static partial Regex Reserved();

    [GeneratedRegex(@"^(?<repo>.+)/report/(?<stamp>\d{8}-\d{6}-\d{5})(?:/(?<file>report\.html|report\.json|report\.md|fix\.md|fix/[a-z0-9-]{1,64}\.md|delete))?$")]
    private static partial Regex ReportPath();
}
