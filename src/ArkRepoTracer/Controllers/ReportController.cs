using System.Globalization;
using System.Text;
using System.Text.Json;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;

namespace ArkRepoTracer.Controllers;

/// <summary>The fix-it prompts, written out once for the page: the whole plan, and one for each recommendation.</summary>
public sealed record FixPrompts(string Plan, IReadOnlyDictionary<string, string> ByKey)
{
    public static readonly FixPrompts None = new("", new Dictionary<string, string>());
}

public sealed record ReportViewModel(TraceReport Report, DateTimeOffset Now, string BaseUrl, int RetainDays, FixPrompts? Prompts = null,
    bool CanDelete = false, bool IsLatest = true)
{
    /// <summary>
    /// The key the badge of a private repository is shown under. It is not the key of the reports, and there is
    /// no way from one to the other. Null for a repository filed by name, whose badge sits beside its reports.
    /// </summary>
    public string? BadgeKey { get; init; }

    public FixPrompts Fix => Prompts ?? FixPrompts.None;

    /// <summary>The report's folder, as it is addressed: <c>github/owner/repo/report/20261205-143015-12345</c>.</summary>
    public string Folder => ReportAddress.Folder(Report.RepoKey, Report.Stamp);

    /// <summary>A report under a private key is reached by its link alone, and so is its badge.</summary>
    public bool ByPrivateKey => ReportAddress.IsPrivateKey(Report.RepoKey);

    /// <summary>
    /// Plan and usage, as this browser read them for this repository within the last few minutes: kept in memory for
    /// the browser that lent the access, never with the report. Null for anyone else, and for that browser later.
    /// </summary>
    public UsageReading? Usage { get; init; }

    /// <summary>Whether plan and usage can be read for this repository at all (GitHub.com only, for now).</summary>
    public bool UsageSupported { get; init; }

    /// <summary>When this host forgets the look shown in <see cref="Usage"/>.</summary>
    public DateTimeOffset? UsageUntil { get; init; }

    /// <summary>How this host can be approved on GitHub, for the access panel of the plan and usage section.</summary>
    public ApprovalKind Approval { get; init; }

    /// <summary>The visitor is just back from approving on GitHub to read plan and usage here: the page starts it.</summary>
    public bool UsageResume { get; init; }
}

/// <summary>
/// The cookie that remembers which traces this browser started. A report filed under a repository's name can be
/// opened by anyone, so the link alone must not be enough to cancel its trace or delete it: the secret in this
/// cookie is. It never appears in an address, and only its hash is stored with the report.
/// </summary>
public static class OwnerCookie
{
    public const string Name = "ark-rt-mine";
    private const int Kept = 24;

    public static List<string> Read(HttpRequest request) =>
        (request.Cookies[Name] ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries).Where(k => ReportStore.IsValidId(k)).Take(Kept).ToList();

    public static void Add(HttpContext http, string ownerKey)
    {
        var keys = Read(http.Request).Where(k => k != ownerKey).Prepend(ownerKey).Take(Kept);
        http.Response.Cookies.Append(Name, string.Join('.', keys), new CookieOptions
        {
            HttpOnly = true, IsEssential = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps,
            MaxAge = TimeSpan.FromDays(90), Path = http.Request.PathBase.HasValue ? http.Request.PathBase.Value : "/",
        });
    }
}

/// <summary>
/// Everything under a repository's folder, addressed the way it is stored:
/// <code>
/// /github/owner/repo                                          the newest report (a redirect)
/// /github/owner/repo/ark-badge.svg  ·  ark-badge.js           the badge: always the newest grade
/// /github/owner/repo/report/20261205-143015-12345/report.html one report, and beside it
///                                              report.json · report.md · fix.md · fix/{key}.md
/// </code>
/// </summary>
public sealed class ReportController : Controller
{
    private const string Route = "/{root:regex(" + ReportAddress.RootPattern + ")}/{**rest}";

    private readonly ReportStore _store;
    private readonly FixPromptService _prompts;
    private readonly BadgeRenderer _badges;
    private readonly TraceRegistry _registry;
    private readonly UsageLooks _looks;
    private readonly GitHubGrants _grants;
    private readonly GitHubOptions _github;

    public ReportController(ReportStore store, FixPromptService prompts, BadgeRenderer badges, TraceRegistry registry, UsageLooks looks,
        GitHubGrants grants, Microsoft.Extensions.Options.IOptions<GitHubOptions> github)
    {
        _store = store;
        _prompts = prompts;
        _badges = badges;
        _registry = registry;
        _looks = looks;
        _grants = grants;
        _github = github.Value;
    }

    /// <summary>Whether a report is of a GitHub.com repository, whose plan and usage can be read beside it.</summary>
    internal static bool UsageSupported(TraceReport report) =>
        report.Repo.Provider == "GitHub" && report.Repo.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && report.Repo.Name.Count(c => c == '/') == 1;

    private void Private()
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    private string Local(string path) => Url.Content("~/" + path);

    [HttpGet(Route), HttpHead(Route)]
    public async Task<IActionResult> Open(string root, string? rest, string? category, string? layout, string? size)
    {
        if (ReportAddress.Parse(root, rest) is not { } target) return NotFound();
        switch (target.File)
        {
            case ReportAddress.BadgeSvg:
                return Badge(target.RepoKey, layout, size);
            case ReportAddress.BadgeJs:
                return BadgeScript(target.RepoKey, layout, size);
            case "" when target.Stamp is null:
                return Newest(target.RepoKey);
            case "":
                return _store.Card(target.RepoKey, target.Stamp!) is { } card ? Redirect(Local($"{card.Folder}/{ReportAddress.ReportHtml}")) : NotFound();
        }

        if (await _store.GetAsync(target.RepoKey, target.Stamp!) is not { } report) return NotFound();
        Private();
        switch (target.File)
        {
            case ReportAddress.ReportHtml:
            {
                var prompts = new FixPrompts(_prompts.Plan(report),
                    report.Recommendations.Items.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => _prompts.Single(report, g.Key) ?? ""));
                // Plan and usage are never part of the report. This browser's own look, if it read them for this
                // repository in the last few minutes, is shown beside it; nobody else's ever is.
                var supported = UsageSupported(report);
                var look = supported ? _looks.Newest(report.Repo.Name, LookCookie.Read(Request)) : null;
                // Back from approving on GitHub to read plan and usage on this very page: the page starts the look.
                var here = (Request.PathBase + Request.Path).Value;
                var resume = supported && _grants.TakeResume(GitHubCookies.Read(Request, GitHubCookies.Grant)) is { Purpose: Purpose.Usage, Back: { } back } &&
                             string.Equals(back, here, StringComparison.Ordinal);
                return View("Index", new ReportViewModel(report, DateTimeOffset.UtcNow, $"{Request.Scheme}://{Request.Host}", _store.RetainDays, prompts,
                    CanDelete: _store.MayDelete(report.RepoKey, report.Stamp, OwnerCookie.Read(Request)),
                    IsLatest: _store.Latest(report.RepoKey)?.Stamp == report.Stamp)
                {
                    BadgeKey = ReportAddress.IsPrivateKey(report.RepoKey) ? await _registry.BadgeIdAsync(report.RepoKey[(ReportAddress.PrivateRoot.Length + 1)..]) : null,
                    Usage = look is null ? null : new UsageReading(look),
                    UsageSupported = supported,
                    UsageUntil = look is null ? null : _looks.Until(look.Id),
                    Approval = _github.Approval,
                    UsageResume = resume,
                });
            }
            case "report.json":
            {
                var options = new JsonSerializerOptions(ReportStore.Json) { WriteIndented = true };
                return File(JsonSerializer.SerializeToUtf8Bytes(report, options), "application/json", FileName(report, "json"));
            }
            case "report.md":
                return File(Encoding.UTF8.GetBytes(ToMarkdown(report)), "text/markdown; charset=utf-8", FileName(report, "md"));
            case "fix.md":
                // The fix plan as a Markdown file: every recommendation, or one category, written as a prompt for an AI agent.
                if (category is not null && RecommendationService.Categories.All(c => c.Key != category)) return NotFound();
                return File(Encoding.UTF8.GetBytes(_prompts.Plan(report, category)), "text/markdown; charset=utf-8",
                    category is null ? FixPlanFileName(report) : FileName(report, "md", $"ark-fix-{category}"));
            case var one when one.StartsWith("fix/", StringComparison.Ordinal):
            {
                // One recommendation as a Markdown prompt.
                var key = one[4..^3];
                if (!FixPromptService.IsValidKey(key) || _prompts.Single(report, key) is not { } prompt) return NotFound();
                return File(Encoding.UTF8.GetBytes(prompt), "text/markdown; charset=utf-8", FileName(report, "md", "ark-fix-" + key));
            }
            default:
                return NotFound();
        }
    }

    /// <summary>
    /// The repository's own address leads to its newest report. A badge from before the newest report was kept
    /// for good may have none left: its link lands on the home page with the repository filled in, ready to be
    /// traced again.
    /// </summary>
    private IActionResult Newest(string repoKey)
    {
        Response.Headers.CacheControl = "no-store";
        if (_store.Latest(repoKey) is { } latest) return Redirect(Local($"{latest.Folder}/{ReportAddress.ReportHtml}"));
        return _store.Badge(repoKey) is { WebUrl: { } web } ? Redirect(Local("?repo=" + Uri.EscapeDataString(web))) : NotFound();
    }

    [HttpPost(Route), ValidateAntiForgeryToken]
    public IActionResult Delete(string root, string? rest)
    {
        if (ReportAddress.Parse(root, rest) is not { File: "delete", Stamp: { } stamp } target) return NotFound();
        if (_store.Card(target.RepoKey, stamp) is null) return RedirectToAction("Index", "Home");
        if (!_store.MayDelete(target.RepoKey, stamp, OwnerCookie.Read(Request))) return StatusCode(StatusCodes.Status403Forbidden);
        _store.Delete(target.RepoKey, stamp);
        return RedirectToAction("Index", "Home");
    }

    /// <summary>
    /// The badge of a repository as an image: its newest grade, at an address that never changes.
    /// <c>?layout=vertical</c> turns the pill into a card, and <c>?size=</c> takes s, m, l, xl or a number of
    /// pixels. A repository that was never traced still answers with a badge, reading "not traced".
    /// </summary>
    private IActionResult Badge(string repoKey, string? layout, string? size)
    {
        var card = _store.Badge(repoKey);
        BadgeHeaders(card);
        return Content(_badges.Render(card, BadgeOptions.Parse(layout, size)).Svg, "image/svg+xml; charset=utf-8");
    }

    /// <summary>The same badge as one script tag for a web page: it adds the image, its size, its alt text and the link.</summary>
    private IActionResult BadgeScript(string repoKey, string? layout, string? size)
    {
        var card = _store.Badge(repoKey);
        BadgeHeaders(card);
        var image = _badges.Render(card, BadgeOptions.Parse(layout, size));
        return Content(BadgeRenderer.EmbedScript(image, linked: card is not null), "text/javascript; charset=utf-8");
    }

    private const string OwnBadgeRoute = "/" + ReportAddress.BadgeRoot + "/{key}/{file}";

    /// <summary>
    /// A badge under a key of its own: <c>/badge/{key}/ark-badge.svg</c> and <c>.js</c>. This is how the badge
    /// of a private repository is shown to the world. The key is not the key of the reports, the image does not
    /// name the repository, and the script adds no link, so the badge can be put anywhere: it tells its reader
    /// the grade, and gives them no way to anything else. A key nobody was given answers "not traced".
    /// </summary>
    [HttpGet(OwnBadgeRoute), HttpHead(OwnBadgeRoute)]
    public async Task<IActionResult> OwnBadge(string key, string file, string? layout, string? size)
    {
        file = file.ToLowerInvariant();
        if (file is not (ReportAddress.BadgeSvg or ReportAddress.BadgeJs)) return NotFound();
        var card = await _registry.BadgeTargetAsync(key.ToLowerInvariant()) is { } filed ? _store.Badge(filed) : null;
        BadgeHeaders(card);
        var image = _badges.Render(card, BadgeOptions.Parse(layout, size));
        return file == ReportAddress.BadgeSvg
            ? Content(image.Svg, "image/svg+xml; charset=utf-8")
            : Content(BadgeRenderer.EmbedScript(image, linked: false), "text/javascript; charset=utf-8");
    }

    private void BadgeHeaders(ReportCard? card)
    {
        // Short, because the address is for the repository, not for one report: a new trace must show up soon.
        Response.Headers.CacheControl = card is null ? "no-store" : "public, max-age=300";
        Response.Headers["X-Robots-Tag"] = "noindex";
    }

    /// <summary>The name the whole fix plan is downloaded under. The page quotes it in the commands it suggests.</summary>
    public static string FixPlanFileName(TraceReport report) => FileName(report, "md", "ark-fix-plan");

    private static string FileName(TraceReport report, string ext, string prefix = "ark-trace")
    {
        var safe = new string(report.Repo.Name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('-');
        return $"{prefix}-{(safe.Length == 0 ? "report" : safe)}-{report.GeneratedAt:yyyyMMdd}.{ext}";
    }

    private static string Md(string? text) =>
        (text ?? "").Replace("\\", "\\\\").Replace("|", "\\|").Replace("`", "\\`").Replace("*", "\\*").Replace("_", "\\_")
            .Replace("<", "&lt;").Replace(">", "&gt;").Replace("[", "\\[").Replace("\r", " ").Replace("\n", " ");

    internal static string ToMarkdown(TraceReport r)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        void Line(string s = "") => sb.Append(s).Append('\n');

        Line($"# ARK Repo Tracer: {Md(r.Repo.Name)}");
        Line();
        Line($"**ARK score {r.Score.Overall}/100, grade {r.Score.Grade}** ({r.Score.Confidence} confidence). {Md(r.Score.Verdict)}");
        Line();
        Line($"Traced {r.GeneratedAt.UtcDateTime.ToString("d MMM yyyy HH:mm", inv)} UTC at `{r.Repo.HeadSha[..Math.Min(8, r.Repo.HeadSha.Length)]}` on `{Md(r.Repo.DefaultBranch)}`. {Md(r.Story.Headline)}");
        Line();
        Line("## Scorecard");
        Line();
        Line("| Dimension | Score | Grade | What moved it most |");
        Line("|---|---:|:---:|---|");
        // The same test as the page: a dimension that adds nothing to the overall score (too little code, or below the
        // coverage floor) has no score or grade of its own here either. Reports from before the rule book use the weight.
        foreach (var d in r.Score.Dimensions)
        {
            var counted = r.Score.RuleBook > 0 ? d.Effective > 0 : d.Weight > 0;
            Line($"| {d.Name} | {(counted ? d.Score.ToString(inv) : "n/a")} | {(counted ? d.Grade : "")} | {Md(d.Summary)} |");
        }
        Line();
        if (r.Score.Actions.Count > 0)
        {
            Line("## What to do next");
            Line();
            var n = 0;
            foreach (var a in r.Score.Actions) Line($"{++n}. **{Md(a.Title)}** ({a.Dimension}). {Md(a.Why)}");
            Line();
        }
        if (r.Recommendations.Items.Count > 0)
        {
            Line("## Recommendations");
            Line();
            Line("Each one is also available as a prompt for an AI agent: see \"Fix it\" in the report, or download the fix plan.");
            Line();
            Line("| Priority | Area | Recommendation | Why |");
            Line("|---|---|---|---|");
            foreach (var x in r.Recommendations.Items)
                Line($"| {FixPromptService.PriorityName(x.Priority)} | {RecommendationService.CategoryName(x.Category)} | {Md(x.Title)} | {Md(x.Why)} |");
            Line();
        }
        Line("## AI contribution");
        Line();
        Line(Md(r.Ai.Headline));
        Line();
        if (r.Ai.Commits > 0)
        {
            Line("| | |");
            Line("|---|---|");
            Line($"| Commits that declare an AI agent | {Fmt.N(r.Ai.Commits)} of {Fmt.N(r.Ai.CommitsConsidered)} ({Fmt.Pct(r.Ai.CommitPct)}) |");
            Line($"| Lines they added | {Fmt.N(r.Ai.LinesAdded)} of {Fmt.N(r.Ai.LinesConsidered)} ({Fmt.Pct(r.Ai.LinePct)}) |");
            Line($"| Estimated share of the source code at HEAD | {Fmt.Pct(r.Ai.HeadPct)} |");
            Line($"| In the last 90 days | {Fmt.Pct(r.Ai.Last90CommitPct)} of commits |");
            Line($"| How it is known | {r.Ai.AgentAuthored} authored by an agent's account, {r.Ai.CoAuthored} by a trailer, {r.Ai.MessageMarked} by a marker in the message |");
            Line();
            Line("| Agent | Commits | Lines added | First seen | Last seen |");
            Line("|---|---:|---:|---|---|");
            foreach (var a in r.Ai.Agents) Line($"| {Md(a.Agent)} | {Fmt.N(a.Commits)} | {Fmt.N(a.LinesAdded)} | {Fmt.Date(a.First)} | {Fmt.Date(a.Last)} |");
            Line();
        }
        if (r.Ai.Tooling.Count > 0)
        {
            Line("Agent files: " + string.Join(", ", r.Ai.Tooling.Take(12).Select(t => $"`{Md(t.Path)}`{(t.AtHead ? "" : " (gone from HEAD)")}")));
            Line();
        }
        Line($"{Md(r.Ai.Basis)} Every figure is a floor: help that leaves no trace in git cannot be counted.");
        Line();
        Line("## At a glance");
        Line();
        Line("| | |");
        Line("|---|---|");
        Line($"| Commits | {Fmt.N(r.Overview.Commits)} ({Fmt.N(r.Overview.MergeCommits)} merges) |");
        Line($"| People | {Fmt.N(r.Overview.Contributors)} (+{r.Overview.Bots} bots), {r.Overview.ActivePeople90} active in the last 90 days |");
        Line($"| History | {Fmt.Date(r.Overview.FirstCommit)} to {Fmt.Date(r.Overview.LastCommit)} |");
        Line($"| At HEAD | {Fmt.N(r.Overview.Files)} files, {Fmt.N(r.Overview.Lines)} lines |");
        Line($"| Branches / tags | {r.Overview.Branches} / {r.Overview.Tags} |");
        Line($"| Bus factor | {r.People.BusFactor.Value} |");
        Line($"| Fix share / revert rate | {Fmt.Pct(r.Reliability.FixPct)} / {Fmt.Pct(r.Reliability.RevertPct)} |");
        Line($"| Tests | {Fmt.Pct(r.Quality.Tests.TestLinePct)} of code lines; {Fmt.Pct(r.Quality.Tests.CodeCommitsWithTestsPct)} of code commits touch tests |");
        var realLive = r.Security.Secrets.Count(x => x.LiveAtHead && !x.InTestPath);
        var placeholders = r.Security.Secrets.Count(x => x.InTestPath);
        Line($"| Secrets | {realLive} live at HEAD, {r.Security.Secrets.Count - realLive - placeholders} in history only, {placeholders} in tests, docs or examples |");
        Line();
        if (r.Security.Secrets.Count > 0)
        {
            Line("## Credentials found");
            Line();
            Line("| | Severity | Kind | Where | Introduced | Live at HEAD |");
            Line("|---|---|---|---|---|:---:|");
            foreach (var s in r.Security.Secrets.Take(30))
                Line($"| {s.Ref} | {s.Severity} | {Md(s.RuleName)} | `{Md(s.File)}`:{s.Line} | {s.Sha} · {Fmt.Date(s.Date)} · {Md(s.Author)} | {(s.LiveAtHead ? "yes" : "no")} |");
            Line();
        }
        if (r.Code.Hotspots.Count > 0)
        {
            Line("## Hotspots");
            Line();
            Line("| File | Commits | Lines | Authors | Fixes |");
            Line("|---|---:|---:|---:|---:|");
            foreach (var h in r.Code.Hotspots.Take(10)) Line($"| `{Md(h.Path)}` | {h.Commits} | {h.Lines} | {h.Authors} | {h.FixCommits} |");
            Line();
        }
        Line("## Top contributors");
        Line();
        Line("| # | Name | Commits | Share | Added | Deleted | Active |");
        Line("|---:|---|---:|---:|---:|---:|---|");
        foreach (var c in r.People.Contributors.Where(c => !c.IsBot).Take(15))
            Line($"| {c.Rank} | {Md(c.Name)} | {Fmt.N(c.Commits)} | {Fmt.Pct(c.SharePct)} | {Fmt.N(c.Added)} | {Fmt.N(c.Deleted)} | {Fmt.Date(c.First)} to {Fmt.Date(c.Last)} |");
        Line();
        Line("## Access");
        Line();
        Line(Md(r.Access.Summary));
        Line();
        foreach (var e in r.Access.Events) Line($"- {e.At.UtcDateTime.ToString("HH:mm:ss", inv)} UTC: {Md(e.Text)}");
        if (r.Caveats.Count > 0)
        {
            Line();
            Line("## Caveats");
            Line();
            foreach (var c in r.Caveats) Line($"- {Md(c)}");
        }
        return sb.ToString();
    }
}
