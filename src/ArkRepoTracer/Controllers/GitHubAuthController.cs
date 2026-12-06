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
/// A page on this host to come back to, from a value a browser sent: a local path and nothing else, so it can never
/// send a visitor to another site. The fragment is dropped; the caller adds the one it means.
/// </summary>
public static class ReturnPath
{
    public const int MaxLength = 600;

    /// <summary>
    /// The page to come back to, or null. Only a report page of this host qualifies (the one place that asks for plan
    /// and usage again): a local path ending in <c>/report.html</c>, with any query and fragment dropped.
    /// </summary>
    public static string? Clean(IUrlHelper url, string? back)
    {
        if (string.IsNullOrWhiteSpace(back) || back.Length > MaxLength) return null;
        var path = back.Split('#', 2)[0].Split('?', 2)[0];
        if (path.Any(char.IsControl) || path.Contains('\\') || path.Contains("/../") || path.Contains("/./")) return null;
        return path.Length > 1 && url.IsLocalUrl(path) && path.EndsWith("/" + ReportAddress.ReportHtml, StringComparison.Ordinal) ? path : null;
    }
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
    /// <param name="purpose">trace | usage: what the page starts when the visitor returns. Both ask GitHub for the one
    /// access a trace reads everything with (<see cref="GitHubAccess.Scopes"/>).</param>
    /// <param name="input">The repository, so the page can carry on with it when the visitor returns.</param>
    /// <param name="back">The page to return to when it is not the home page: a report whose plan and usage are read again.</param>
    [HttpPost("/auth/github/start"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public IActionResult Start([FromForm] string? purpose, [FromForm] string? input, [FromForm] string? back)
    {
        if (!_web.Enabled) return NotFound();
        var parsed = _intake.Read(input);
        if (!parsed.Ok) return Json(new { ok = false, message = parsed.Error });
        // Kept without any credential the pasted text carried: an approval on GitHub replaces it.
        var start = _web.Begin(Purposes.Parse(purpose), RepoIntake.Reference(parsed.Repo!), CallbackUrl(), ReturnPath.Clean(Url, back))!;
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
        // Back to the page the visitor left: a report whose plan and usage they asked to read again, or the home page.
        // The return path was checked to be local when it was stored, and is checked again here.
        var report = ReturnPath.Clean(Url, back.Back);
        if (back.Handle is { } handle)
        {
            GitHubCookies.Set(HttpContext, GitHubCookies.Grant, handle, GitHubGrants.Keep);
            return Redirect(report is null ? Url.Content("~/") : report + "#usage");
        }
        if (report is not null) return Redirect($"{report}?github={back.Outcome}#usage");
        var query = $"?github={back.Outcome}" + (back.Input is { } input ? $"&repo={Uri.EscapeDataString(input)}" : "");
        return Redirect(Url.Content("~/") + query);
    }

    // ---- by a typed code (the device flow; only when its client id is configured) ----

    /// <summary>Starts an approval by a typed code, for the one access a trace reads everything with.</summary>
    [HttpPost("/auth/github/device"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public async Task<IActionResult> DeviceStart(CancellationToken ct)
    {
        if (!_device.Enabled) return NotFound();
        var start = await _device.StartAsync(ct);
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
