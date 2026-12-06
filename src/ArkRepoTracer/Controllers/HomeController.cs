using System.Text.Json;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Controllers;

/// <param name="SelfBadge">What ARK Repo Tracer's own badge shows on this host, or null when this host never traced it.</param>
/// <param name="BaseUrl">Scheme and host of the request, for the embed snippets a visitor copies to another site.</param>
/// <param name="Resume">The visitor is just back from approving on GitHub: the page starts the trace they had asked for.</param>
public sealed record HomeViewModel(List<ReportCard> Recent, ApprovalKind Approval, int RetainDays, string? Prefill,
    ReportCard? SelfBadge = null, string BaseUrl = "", bool Resume = false);

public sealed record ErrorViewModel(int Status, string Title, string Message);

public sealed class HomeController : Controller
{
    private readonly ReportStore _store;
    private readonly GitHubOptions _github;
    private readonly GitHubGrants _grants;
    private readonly UsageLexicon _lexicon;

    public HomeController(ReportStore store, IOptions<GitHubOptions> github, GitHubGrants grants, UsageLexicon lexicon)
    {
        _store = store;
        _github = github.Value;
        _grants = grants;
        _lexicon = lexicon;
    }

    /// <summary>
    /// This application's own repository. The home page shows its badge, embedded exactly as a report tells a
    /// visitor to embed theirs, but only once this host has traced it: a badge that reads "not traced" proves nothing.
    /// </summary>
    public const string SelfRepoKey = "github/ir-dev/ark-repo-tracer";

    [HttpGet("/")]
    public IActionResult Index(string? repo)
    {
        // Back from approving on GitHub for a trace: the repository is the one that was asked about before leaving.
        var resume = _grants.TakeResume(GitHubCookies.Read(Request, GitHubCookies.Grant)) is { Purpose: Purpose.Trace } back ? back : null;
        if (resume is not null) Response.Headers.CacheControl = "no-store";
        return View(new HomeViewModel(_store.RecentPublic(8), _github.Approval, _store.RetainDays,
            resume?.Input ?? (repo is { Length: <= 2000 } ? repo : null), _store.Badge(SelfRepoKey), $"{Request.Scheme}://{Request.Host}",
            Resume: resume is not null));
    }

    /// <summary>The rule book behind the AI contribution section, rendered straight from AiContributionService.</summary>
    [HttpGet("/method/ai")]
    public IActionResult AiMethod() => View();

    /// <summary>The rule book behind the ARK score, rendered straight from ScoreRuleBook, with a worked example scored live.</summary>
    [HttpGet("/method/score")]
    public IActionResult ScoreMethod() => View();

    /// <summary>The same rule book as data, serialised the way reports are.</summary>
    [HttpGet("/method/score.json")]
    public IActionResult ScoreMethodJson() =>
        Content(ScoreRuleBook.Json(new JsonSerializerOptions(ReportStore.Json) { WriteIndented = true }), "application/json; charset=utf-8");

    /// <summary>
    /// The GitHub usage lexicon, readable: every problem with how GitHub counts it, its signals and causes, and every
    /// resolution with its impact, effort, risk, steps, commands, caveats and sources. Generic knowledge, no account in it.
    /// </summary>
    [HttpGet("/method/usage")]
    public IActionResult UsageMethod() => View(_lexicon);

    /// <summary>The lexicon file itself, byte for byte as the app ships it.</summary>
    [HttpGet("/method/usage-lexicon.json")]
    public IActionResult UsageLexiconJson() =>
        _lexicon.Raw.Length == 0 ? NotFound() : File(_lexicon.Raw, "application/json; charset=utf-8");

    [Route("/error/{status:int?}")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error(int? status)
    {
        var code = status ?? (Response.StatusCode >= 400 ? Response.StatusCode : 500);
        var (title, message) = code switch
        {
            404 => ("Nothing here", "That page or report does not exist. Reports are removed after a while; trace the repository again to get a fresh one."),
            429 => ("Slow down a little", "Too many traces were started from your address. Try again in a while."),
            400 => ("That request was not understood", "Reload the page and try again."),
            _ => ("Something went wrong", "The error was logged. Nothing from your repository was kept."),
        };
        Response.StatusCode = code;
        return View(new ErrorViewModel(code, title, message));
    }
}
