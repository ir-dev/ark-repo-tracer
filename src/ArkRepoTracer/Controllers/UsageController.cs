using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Controllers;

/// <param name="Until">When this host forgets the look.</param>
public sealed record UsageShowModel(UsageReading Reading, ApprovalKind Approval, DateTimeOffset? Until = null);

/// <summary>The keys of the looks this browser asked for. Its own cookie, so looks never push out a trace's proof of ownership.</summary>
public static class LookCookie
{
    public const string Name = "ark-rt-look";
    private const int Kept = 6;

    public static List<string> Read(HttpRequest request) =>
        (request.Cookies[Name] ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries).Where(ReportStore.IsValidId).Take(Kept).ToList();

    public static void Add(HttpContext http, string ownerKey)
    {
        var keys = Read(http.Request).Where(k => k != ownerKey).Prepend(ownerKey).Take(Kept);
        http.Response.Cookies.Append(Name, string.Join('.', keys), new CookieOptions
        {
            HttpOnly = true, IsEssential = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps,
            MaxAge = UsageLooks.MaxKeep + TimeSpan.FromMinutes(5), Path = http.Request.PathBase.HasValue ? http.Request.PathBase.Value : "/",
        });
    }
}

/// <summary>
/// Plan and usage: the owner's plan, what it includes, and how much of it is used this month, beside what the
/// repository itself takes up. GitHub only, for now. A trace takes the look along with the history, and the report
/// page shows it; this is the look's own page, with everything in it.
/// </summary>
public sealed class UsageController : Controller
{
    private readonly GitHubOptions _github;
    private readonly UsageLooks _looks;

    public UsageController(IOptions<GitHubOptions> github, UsageLooks looks)
    {
        _github = github.Value;
        _looks = looks;
    }

    /// <summary>
    /// There is one road now: a trace reads plan and usage along with the history. The old address of the plan and
    /// usage form leads to the one form, with the repository carried over.
    /// </summary>
    [HttpGet("/usage")]
    public IActionResult Index(string? repo) =>
        Redirect(Url.Content("~/") + (repo is { Length: > 0 and <= 2000 } ? "?repo=" + Uri.EscapeDataString(repo) : ""));

    /// <param name="plan">The plan the visitor says the account is on (free, pro, free-org, team, enterprise), used
    /// only when GitHub did not name one, so that limits can be shown without access.</param>
    [HttpGet("/usage/{id}")]
    public IActionResult Show(string id, string? plan)
    {
        Response.Headers.CacheControl = "no-store";
        if (_looks.Get(id, LookCookie.Read(Request)) is not { } look)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return View("Gone");
        }
        return View(new UsageShowModel(new UsageReading(look, GitHubPlans.FromKey(plan, look.Facts.OwnerIsOrg)), _github.Approval, _looks.Until(look.Id)));
    }

    /// <summary>
    /// Forgets a look now, before its minutes are up, for a browser on a shared computer. Only a browser holding the
    /// look's key can; it lands back on the report it came from, or on the home page.
    /// </summary>
    [HttpPost("/usage/{id}/forget"), ValidateAntiForgeryToken]
    public IActionResult Forget(string id, [FromForm] string? back)
    {
        _looks.Forget(id, LookCookie.Read(Request));
        return LocalRedirect(ReturnPath.Clean(Url, back) is { } to ? to + "#usage" : Url.Content("~/"));
    }
}
