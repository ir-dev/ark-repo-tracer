using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Controllers;

/// <param name="Resume">The visitor is just back from approving on GitHub: the page takes the look they had asked for.</param>
public sealed record UsageHomeModel(ApprovalKind Approval, string? Prefill, bool Resume = false);

public sealed record UsageShowModel(UsageReading Reading, ApprovalKind Approval);

/// <summary>
/// Looks at plan and usage, kept in this host's memory for a short while, each for the one browser that asked.
/// A look holds what GitHub answered and never the credential that asked. Nothing of it is written to disk.
/// </summary>
public sealed class UsageLooks(IMemoryCache cache)
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);

    public void Put(UsageSnapshot look) => cache.Set("look:" + look.Id, look, Keep);

    /// <summary>The look, if it is still kept and this browser holds the key it was given with it.</summary>
    public UsageSnapshot? Get(string? id, IReadOnlyCollection<string> ownerKeys) =>
        ReportStore.IsValidId(id) && cache.TryGetValue("look:" + id, out UsageSnapshot? look) && look is not null && ownerKeys.Contains(look.OwnerKey)
            ? look : null;
}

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
            MaxAge = UsageLooks.Keep + TimeSpan.FromMinutes(5), Path = http.Request.PathBase.HasValue ? http.Request.PathBase.Value : "/",
        });
    }
}

/// <summary>
/// Plan and usage: the owner's plan, what it includes, and how much of it is used this month, beside what the
/// repository itself takes up. GitHub only, for now. A look is taken by the intake; this shows it.
/// </summary>
public sealed class UsageController : Controller
{
    private readonly GitHubOptions _github;
    private readonly GitHubGrants _grants;
    private readonly UsageLooks _looks;

    public UsageController(IOptions<GitHubOptions> github, GitHubGrants grants, UsageLooks looks)
    {
        _github = github.Value;
        _grants = grants;
        _looks = looks;
    }

    [HttpGet("/usage")]
    public IActionResult Index(string? repo)
    {
        // Back from approving on GitHub for a look: the repository is the one that was asked about before leaving.
        var resume = _grants.TakeResume(GitHubCookies.Read(Request, GitHubCookies.Grant)) is { Purpose: Purpose.Usage } back ? back : null;
        if (resume is not null) Response.Headers.CacheControl = "no-store";
        return View(new UsageHomeModel(_github.Approval, resume?.Input ?? (repo is { Length: <= 2000 } ? repo : null), resume is not null));
    }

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
        return View(new UsageShowModel(new UsageReading(look, GitHubPlans.FromKey(plan, look.Facts.OwnerIsOrg)), _github.Approval));
    }
}
