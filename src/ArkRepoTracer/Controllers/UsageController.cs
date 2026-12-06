using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

namespace ArkRepoTracer.Controllers;

public sealed record UsageHomeModel(bool DeviceFlow, string? Prefill);

public sealed record UsageShowModel(UsageReading Reading, bool DeviceFlow);

/// <summary>The access panel, on the first page (filled in by script once the owner is known) and on a look.</summary>
/// <param name="OwnerIsOrg">Which checklist to show: an organization's, a person's, or (null) both.</param>
public sealed record UsageAccessModel(bool DeviceFlow, bool Open, bool? OwnerIsOrg = null, string? Owner = null, string? Repo = null,
    string Title = "Lend read access for one look", string? Message = null);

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
/// Plan and usage: paste a repository, lend read access, and see the owner's plan, what it includes, and how much of
/// it is used this month, beside what the repository itself takes up. GitHub only, for now.
/// </summary>
public sealed class UsageController : Controller
{
    private readonly RepoReferenceParser _parser;
    private readonly PlanUsageService _usage;
    private readonly GitHubDeviceFlow _device;
    private readonly UsageLooks _looks;

    public UsageController(RepoReferenceParser parser, PlanUsageService usage, GitHubDeviceFlow device, UsageLooks looks)
    {
        _parser = parser;
        _usage = usage;
        _device = device;
        _looks = looks;
    }

    [HttpGet("/usage")]
    public IActionResult Index(string? repo) => View(new UsageHomeModel(_device.Enabled, repo is { Length: <= 2000 } ? repo : null));

    /// <summary>
    /// One look. The credential (a lent token, a one-time GitHub approval, or one embedded in the pasted link) is used
    /// for the calls of this request and wiped before the answer leaves. Without one, only what GitHub shows anyone is read.
    /// </summary>
    [HttpPost("/usage/check"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public async Task<IActionResult> Check([FromForm] StartRequest request, CancellationToken ct)
    {
        var parsed = _parser.Parse(request.Input);
        if (!parsed.Ok) return Json(new { status = "invalid", message = parsed.Error });
        var repo = parsed.Repo!;
        if (!PlanUsageService.Supports(repo))
            return Json(new { status = "unsupported", message = $"Plan and usage reads GitHub.com repositories for now; this one is on {repo.ProviderName}. You can still trace it from the home page." });

        RepoCredential? credential = null;
        var mode = "none";
        if (!string.IsNullOrWhiteSpace(request.Token) && request.Token.Length <= 4096) { credential = new RepoCredential(null, request.Token.Trim()); mode = "token"; }
        // One approval on GitHub, one look: the grant is taken here and forgotten.
        else if (_device.TakeGrant(request.Grant) is { } granted) { credential = granted; mode = "device"; }
        else if (parsed.EmbeddedCredential is { } embedded) { credential = embedded; mode = "token"; }

        try
        {
            var outcome = await _usage.LookAsync(repo, credential, mode, ct);
            switch (outcome.Status)
            {
                case "ready":
                    var look = outcome.Snapshot!;
                    _looks.Put(look);
                    LookCookie.Add(HttpContext, look.OwnerKey);
                    return Json(new { status = "ready", url = Url.Action(nameof(Show), new { id = look.Id }) });
                case "auth":
                    return Json(new
                    {
                        status = "auth",
                        message = outcome.Message,
                        owner = outcome.Owner,
                        org = outcome.OwnerIsOrg,
                        refused = outcome.TokenRefused,
                        repo = repo.DisplayName,
                        links = new
                        {
                            user = PlanUsageService.TokenFormUrl(false, outcome.Owner, DateTimeOffset.UtcNow),
                            org = PlanUsageService.TokenFormUrl(true, outcome.Owner, DateTimeOffset.UtcNow),
                        },
                    });
                default:
                    return Json(new { status = "blocked", message = outcome.Message });
            }
        }
        finally
        {
            credential?.Wipe();
        }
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
        return View(new UsageShowModel(new UsageReading(look, GitHubPlans.FromKey(plan, look.Facts.OwnerIsOrg)), _device.Enabled));
    }
}
