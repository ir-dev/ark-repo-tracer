using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArkRepoTracer.Controllers;

/// <summary>
/// The two small cookies of an approval by redirect. Both are for this browser only, HttpOnly, and gone in minutes.
/// Lax, not Strict: the visitor arrives at the callback from github.com, and a Strict cookie would stay behind.
/// </summary>
public static class GitHubCookies
{
    /// <summary>Ties the return from GitHub to the browser that left for it.</summary>
    public const string State = "ark-rt-gh";

    /// <summary>The handle of an approval that came back, until the first start uses it. Never the token.</summary>
    public const string Grant = "ark-rt-grant";

    public static string? Read(HttpRequest request, string name) => request.Cookies[name] is { } value && ReportStore.IsValidId(value) ? value : null;

    private static CookieOptions Options(HttpContext http, TimeSpan? keep) => new()
    {
        HttpOnly = true, IsEssential = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps,
        MaxAge = keep, Path = http.Request.PathBase.HasValue ? http.Request.PathBase.Value : "/",
    };

    public static void Set(HttpContext http, string name, string value, TimeSpan keep) => http.Response.Cookies.Append(name, value, Options(http, keep));

    public static void Clear(HttpContext http, string name) => http.Response.Cookies.Delete(name, Options(http, null));
}

/// <summary>
/// Approving this host on GitHub, both ways. By redirect when a client secret is configured: one click, and GitHub
/// sends the visitor back. By a typed code otherwise. Either ends as a grant the common intake picks up.
/// </summary>
public sealed class GitHubAuthController : Controller
{
    private readonly GitHubWebFlow _web;
    private readonly GitHubDeviceFlow _device;
    private readonly RepoIntake _intake;

    public GitHubAuthController(GitHubWebFlow web, GitHubDeviceFlow device, RepoIntake intake)
    {
        _web = web;
        _device = device;
        _intake = intake;
    }

    /// <summary>This host's own address of the callback, which has to be registered on the OAuth app as it is.</summary>
    private string CallbackUrl() => $"{Request.Scheme}://{Request.Host}{Request.PathBase}{GitHubWebFlow.CallbackPath}";

    // ---- by redirect (only when a client id and a client secret are configured) ----

    /// <summary>
    /// Says where on github.com to send the visitor. The page goes there itself: a redirect answered to a form post
    /// would be stopped by this site's own form-action policy.
    /// </summary>
    /// <param name="purpose">trace | usage. Each asks GitHub only for the scopes its destination reads.</param>
    /// <param name="input">The repository, so the page can carry on with it when the visitor returns.</param>
    [HttpPost("/auth/github/start"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public IActionResult Start([FromForm] string? purpose, [FromForm] string? input)
    {
        if (!_web.Enabled) return NotFound();
        var parsed = _intake.Read(input);
        if (!parsed.Ok) return Json(new { ok = false, message = parsed.Error });
        // Kept without any credential the pasted text carried: an approval on GitHub replaces it.
        var start = _web.Begin(Purposes.Parse(purpose), RepoIntake.Reference(parsed.Repo!), CallbackUrl())!;
        GitHubCookies.Set(HttpContext, GitHubCookies.State, start.Nonce, GitHubWebFlow.Wait);
        return Json(new { ok = true, url = start.Url });
    }

    /// <summary>
    /// GitHub sends the visitor back here. On approval the grant's handle goes into a cookie and the visitor to the
    /// page they left, which starts what they had asked for. Otherwise the page says what happened.
    /// </summary>
    [HttpGet(GitHubWebFlow.CallbackPath)]
    public async Task<IActionResult> Callback(string? code, string? state, string? error, CancellationToken ct)
    {
        if (!_web.Enabled) return NotFound();
        Response.Headers.CacheControl = "no-store";
        var nonce = GitHubCookies.Read(Request, GitHubCookies.State);
        GitHubCookies.Clear(HttpContext, GitHubCookies.State);

        var back = await _web.CompleteAsync(state, code, error, nonce, ct);
        var page = back.Purpose == Purpose.Usage ? "~/usage" : "~/";
        if (back.Handle is { } handle)
        {
            GitHubCookies.Set(HttpContext, GitHubCookies.Grant, handle, GitHubGrants.Keep);
            return Redirect(Url.Content(page));
        }
        var query = $"?github={back.Outcome}" + (back.Input is { } input ? $"&repo={Uri.EscapeDataString(input)}" : "");
        return Redirect(Url.Content(page) + query);
    }

    // ---- by a typed code (the device flow; only when its client id is configured) ----

    /// <param name="purpose">trace | usage. Each asks GitHub only for the scopes its destination reads.</param>
    [HttpPost("/auth/github/device"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public async Task<IActionResult> DeviceStart([FromForm] string? purpose, CancellationToken ct)
    {
        if (!_device.Enabled) return NotFound();
        var start = await _device.StartAsync(ct, GitHubDeviceFlow.ScopeFor(Purposes.Parse(purpose)));
        return start is null
            ? Json(new { ok = false, message = "GitHub did not start the authorisation. Use a token instead." })
            : Json(new { ok = true, handle = start.Handle, code = start.UserCode, url = start.VerificationUri, interval = start.Interval, expires = start.ExpiresIn });
    }

    [HttpPost("/auth/github/device/poll"), ValidateAntiForgeryToken]
    public async Task<IActionResult> DevicePoll([FromForm] string? handle, CancellationToken ct)
    {
        if (!_device.Enabled || !ReportStore.IsValidId(handle)) return NotFound();
        var poll = await _device.PollAsync(handle!, ct);
        return Json(new { state = poll.State, message = poll.Message });
    }
}
