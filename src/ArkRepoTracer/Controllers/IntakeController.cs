using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Controllers;

/// <summary>The one form, on the home page.</summary>
/// <param name="Resume">The visitor is just back from approving on GitHub: the page starts what they had asked for.</param>
public sealed record IntakeModel(ApprovalKind Approval, string? Prefill, bool Resume = false);

/// <summary>
/// The access panel. Under the home page's form the script fills it in from the answer to a start; a report page's
/// plan and usage section, and a look's own page, open it filled in.
/// </summary>
/// <param name="OwnerIsOrg">Which token form to show for a GitHub repository: an organization's, a person's, or (null) both.</param>
/// <param name="GitHub">A GitHub.com repository, which the one access reads everything of; false for another host; null
/// while not known (the script says, from the answer to a start).</param>
public sealed record AccessPanelModel(Purpose Purpose, ApprovalKind Approval, bool Open = false, bool? OwnerIsOrg = null, string? Owner = null,
    string? Repo = null, string? Title = null, string? Message = null, bool? GitHub = null);

/// <summary>
/// The one road. Paste a repository and a trace reads everything: the whole history for the ARK score and, for a
/// GitHub.com repository, the owner's plan and usage beside it, all with one access lent once (see
/// <see cref="GitHubAccess"/>). Without access, everything anyone may read is read and the rest is shown as not
/// available. A look at plan and usage on its own is what a report page asks for when it reads them again.
/// </summary>
public sealed class IntakeController : Controller
{
    private readonly RepoIntake _intake;
    private readonly AccessProbeService _probe;
    private readonly TraceCoordinator _coordinator;
    private readonly GitHubGrants _grants;
    private readonly GitHubOptions _github;
    private readonly ReportStore _store;
    private readonly TraceRegistry _registry;
    private readonly PlanUsageService _usage;
    private readonly UsageLooks _looks;
    private readonly UsageLookRunner _runner;
    private readonly TracerOptions _options;
    private readonly ILogger<IntakeController> _log;
    private readonly ProviderClient _api;

    public IntakeController(RepoIntake intake, AccessProbeService probe, TraceCoordinator coordinator, GitHubGrants grants,
        IOptions<GitHubOptions> github, ReportStore store, TraceRegistry registry, PlanUsageService usage, UsageLooks looks,
        UsageLookRunner runner, IOptions<TracerOptions> options, ILogger<IntakeController> log, ProviderClient api)
    {
        _api = api;
        _intake = intake;
        _probe = probe;
        _coordinator = coordinator;
        _grants = grants;
        _github = github.Value;
        _store = store;
        _registry = registry;
        _usage = usage;
        _looks = looks;
        _runner = runner;
        _options = options.Value;
        _log = log;
    }

    private string ReportUrl(string folder) => Url.Content($"~/{folder}/{ReportAddress.ReportHtml}");

    /// <summary>The road is open: the page moves on to <paramref name="url"/>.</summary>
    private JsonResult Go(string? url, string message) => Json(new { status = "go", url, message });

    /// <param name="status">invalid | unsupported | blocked | busy</param>
    private JsonResult Stop(string status, string? message) => Json(new { status, message });

    /// <summary>Two requests carried one approval (a second click, a second tab): the first took it.</summary>
    private const string AlreadyUsed = "That approval on GitHub has just been used by another request, a second click or tab. Approve again to start another.";

    /// <summary>Step 1, offline: how the pasted text reads. Called as the visitor types; touches no network.</summary>
    [HttpPost("/intake/resolve"), ValidateAntiForgeryToken]
    public IActionResult Resolve([FromForm] string? input)
    {
        var parsed = _intake.Read(input);
        if (!parsed.Ok) return Json(new { ok = false, message = parsed.Error });
        var repo = parsed.Repo!;
        return Json(new
        {
            ok = true,
            provider = repo.ProviderName,
            name = repo.DisplayName,
            host = repo.Host,
            branch = repo.Branch,
            notes = parsed.Notes,
            hasCredential = parsed.EmbeddedCredential is not null,
            // Every repository can be traced. Plan and usage, read along with it, is for GitHub.com repositories.
            usage = PlanUsageService.Supports(repo),
        });
    }

    /// <summary>
    /// The common steps, then a trace (or a look on its own). Either way, the answer has one shape: <c>go</c> with the
    /// page to open, <c>choose</c> with the two reports a public GitHub repository can have, <c>auth</c> with what to
    /// lend, or a refusal (<c>invalid</c>, <c>unsupported</c>, <c>blocked</c>, <c>busy</c>).
    /// </summary>
    [HttpPost("/intake/start"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public async Task<IActionResult> Start([FromForm] StartRequest request, CancellationToken ct)
    {
        // An approval that came back through the redirect waits in a cookie, not in the page. It rides on the
        // first start after it and on no later one: the cookie goes now, and whatever the start leaves of the
        // approval is wiped when it ends.
        var returned = string.IsNullOrEmpty(request.Grant) ? GitHubCookies.Read(Request, GitHubCookies.Grant) : null;
        if (returned is not null)
        {
            request.Grant = returned;
            GitHubCookies.Clear(HttpContext, GitHubCookies.Grant);
        }
        try
        {
            if (_intake.Open(request, out var error) is not { } intake) return Stop("invalid", error);
            return intake.Purpose switch
            {
                Purpose.Usage => await LookAsync(intake, ReturnPath.Clean(Url, request.Back), ct),
                _ => await TraceAsync(intake, ct),
            };
        }
        finally
        {
            // Nothing is left when a trace or a look took it; an approval that was not needed ends here.
            if (returned is not null) _grants.Take(returned)?.Wipe();
        }
    }

    // ---- a trace: the history, and plan and usage beside it ----

    /// <summary>
    /// Checks access and, when the repository can be read, queues the trace and starts the look at plan and usage
    /// beside it. Access is always checked without a credential first, so a token is never given to git for a
    /// repository that is public; for a public GitHub repository the access lent reads the owner's plan, bill and
    /// packages on api.github.com, and nothing else, and is gone when that look ends, seconds later.
    /// <para>
    /// Before anything is traced the visitor knows which way they are going. A private repository asks for access.
    /// A public GitHub repository that came with nothing lent asks which report: the one anyone may have, now, or the
    /// one with the owner's plan, usage and packages, for access lent once (<see cref="AccessPlan.AsksFirst"/>).
    /// </para>
    /// </summary>
    private async Task<IActionResult> TraceAsync(Intake intake, CancellationToken ct)
    {
        var repo = intake.Repo;
        var lent = intake.Credential;
        // A token typed or pasted belongs to this request from the start. An approval on GitHub does once it is spent,
        // below: until then it stays with the host, so a visitor turned away (a repository the approval cannot read)
        // can try again with it. Whatever this request owns and does not hand to a trace is wiped when it ends.
        var owns = intake.Mode != "device";
        var handed = false;
        try
        {
            var probe = await _probe.ProbeAsync(repo, null, ct);
            var isPublic = probe.State == AccessState.Public;
            if (probe.State is AccessState.AuthRequired or AccessState.NotFound && lent is not null)
                probe = await _probe.ProbeAsync(repo, lent, ct);
            if (probe.Resolved is not null) repo = probe.Resolved;

            if (!probe.CanTrace)
            {
                if (probe.State is not (AccessState.AuthRequired or AccessState.AuthFailed)) return Stop("blocked", probe.Message);
                return await AuthAsync(repo, probe.State == AccessState.AuthFailed ? "That credential was not accepted" : $"{repo.DisplayName} needs your permission",
                    "needs access", probe.Message, ct);
            }

            // Public, on GitHub, nothing lent and nothing chosen yet: two reports are possible, so the visitor is asked
            // which one before anything is traced. Nothing is spent, queued or written down for the question: the
            // host's record starts with a trace. The answer carries what the access panel needs, should they lend.
            if (AccessPlan.AsksFirst(isPublic, lent, PlanUsageService.Supports(repo), intake.WithoutAccess))
                return await AccessAnswerAsync("choose", repo, "Lend GitHub access for the enhanced report", "public",
                    $"{repo.DisplayName} is public, so git needs nothing: the access is used only on api.github.com, for the owner's plan, usage and packages.",
                    ct, note: probe.Message);

            // The enhanced report, asked for with a typed token: GitHub is asked once, with it, whether it knows the
            // token, before anything is traced or spent. A token it refuses (mistyped, cut short, expired, revoked) keeps
            // the visitor at the access panel instead of turning quietly into the standard report. It is one call on
            // api.github.com before the look, not one of the look's own (the look's count and its list of questions do
            // not include it; the access panel says "one more"); git still gets nothing for a public repository.
            // Anything short of a plain refusal lets the trace go ahead, and the look tells the rest.
            if (isPublic && intake.Mode == "token" && lent is not null && PlanUsageService.Supports(repo) && await GitHubRefusesAsync(repo, lent, ct))
                return await AuthAsync(repo, "GitHub did not accept that token", "not accepted",
                    "It may be mistyped or cut short, or it has expired or been revoked. Copy the whole token again (it starts with github_pat_ or ghp_)" +
                    (_github.Approval != ApprovalKind.None ? ", approve on GitHub instead," : "") + " or trace without access.", ct);

            // The repository can be read: from here on the access is used, and one approval pays for one trace.
            if (!intake.Spend()) return Stop("blocked", AlreadyUsed);
            owns = true;

            // The one access, split by where it may go (see AccessPlan).
            var access = AccessPlan.For(isPublic, lent, PlanUsageService.Supports(repo));
            var mode = access.Git is null ? "public" : intake.Mode;
            var lookAccess = access.Api is null ? "none" : intake.Mode == "embedded" ? "token" : intake.Mode;
            var lookOwner = access.Look ? GitHubGrants.NewHandle() : null;

            var client = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // From here on the repository can be read, so the request is one for the host's record: which repository,
            // public or private, when, and from which address and browser. The repository's key is made on first sight.
            // Nothing of plan and usage is ever written there.
            var isPrivate = access.Git is not null;
            var who = ClientInfo.Of(HttpContext);
            var repoId = await _registry.RepoIdAsync(repo, isPrivate);
            Task Note(string outcome, string? traceId = null, ReportCard? report = null, string? note = null) =>
                _registry.RecordAsync(repo, repoId, isPrivate, mode, who, outcome, traceId, report, note);

            if (access.Git is null)
            {
                // Already being traced, by this visitor or another: watch that trace. The repository is not cloned
                // twice. That trace takes no look for this visitor, so the look is taken here.
                if (_coordinator.FindActive(repo) is { } running)
                {
                    await Note("joined", running.Id);
                    await LookNowAsync(repo, access.Api?.Copy(), lookAccess, lookOwner, ct);
                    return Go(Url.Action(nameof(TraceController.Watch), "Trace", new { id = running.Id }), "Access settled. Starting the trace…");
                }

                // Nothing has been pushed since the last report: a second clone would only say the same again. Plan
                // and usage change by the hour, so they are read afresh.
                if (_store.FindUnchanged(ReportAddress.RepoKey(repo), probe.Refs, TraceEngine.Version, Analysis.ScoreRuleBook.Version, TimeSpan.FromHours(_options.ReuseUnchangedHours)) is { } same)
                {
                    _log.LogInformation("{Provider} repository unchanged since {Stamp}: its report is reused", repo.ProviderName, same.Stamp);
                    await Note("reused", report: same);
                    await LookNowAsync(repo, access.Api?.Copy(), lookAccess, lookOwner, ct);
                    return Go(ReportUrl(same.Folder), "Nothing has been pushed since this repository was last traced. Opening that report…");
                }
            }

            if (_coordinator.OverBudget(client))
            {
                await Note("refused", note: "The visitor's hourly budget of traces was spent.");
                return Stop("busy", "You have started a lot of traces in the last hour. Give it a little while and try again.");
            }

            var job = new TraceJob
            {
                Repo = repo, Probe = probe, Credential = access.Git, AccessMode = mode, ClientKey = client, RepoId = repoId,
            };
            // The ledger goes into the report, and a public repository's report is public: it says what git was given,
            // and, for any GitHub repository alike, that plan and usage were read apart. Whether access was lent for
            // them, and what they showed, is not its business.
            job.Log(mode switch
            {
                "public" => "Access checked: the repository is public, so git was given no credential.",
                "device" => "Access checked: private. You authorised this host on GitHub; the token is held in memory for this trace only." +
                            (lent?.Revokes == true ? " This host asks GitHub to revoke it once the clone and the look at plan and usage are done." : ""),
                "embedded" => "Access checked: private. The credential embedded in the pasted link is held in memory for this trace only.",
                _ => "Access checked: private. The token you lent is held in memory for this trace only.",
            });
            if (lookOwner is not null)
                job.Log("Plan and usage were read apart, for the browser that asked. Nothing of them is in this report.");
            // The look starts now, beside the trace and not behind the queue, with its own copy of the access, which
            // it wipes when it ends.
            if (lookOwner is not null) job.Look = _runner.Start(repo, access.Api?.Copy(), lookAccess, lookOwner, job);
            // Written down before the trace is queued: a trace can end the moment a worker takes it up, and the end
            // has to find its row.
            await Note("queued", job.Id);
            if (!_coordinator.TryEnqueue(job))
            {
                await _registry.FinishAsync(job, refusedBecause: "The queue of traces was full.");
                return Stop("busy", "The harbour is full: too many traces are queued. Try again in a few minutes.");
            }
            // The trace holds the access now when git needs it, and wipes it once the clone is done. For a public
            // repository the look holds the only copy it needs, and this request's goes when it ends.
            handed = access.Git is not null;
            OwnerCookie.Add(HttpContext, job.OwnerKey);
            if (lookOwner is not null) LookCookie.Add(HttpContext, lookOwner);
            _log.LogInformation("Trace {Id} queued for {Provider} repository ({Mode} access)", job.Id, repo.ProviderName, mode);
            return Go(Url.Action(nameof(TraceController.Watch), "Trace", new { id = job.Id }), "Access settled. Starting the trace…");
        }
        finally
        {
            // Lent for one public repository that git did not need, or for a request turned away: nothing is kept.
            if (owns && !handed) lent?.Wipe();
        }
    }

    /// <summary>
    /// The look at plan and usage, when no trace of this request takes it: the history is already being traced, or
    /// was traced and nothing has moved since. Taken here, before the answer leaves, so the report opens with it.
    /// The credential is this look's own and is wiped when it ends. A failure here never stands in the way of the report.
    /// </summary>
    private async Task LookNowAsync(RepoRef repo, RepoCredential? credential, string access, string? owner, CancellationToken ct)
    {
        if (owner is null)
        {
            credential?.Wipe();
            return;
        }
        if (await _runner.RunAsync(repo, credential, access, owner, null, ct) is not null) LookCookie.Add(HttpContext, owner);
    }

    /// <summary>
    /// Whether GitHub refuses <paramref name="credential"/> outright (401) when asked, with it, about a repository it
    /// shows anyone. Busy, slow or any other answer is not a refusal: the trace goes ahead and the look says the rest.
    /// Nothing GitHub answers is kept.
    /// </summary>
    private async Task<bool> GitHubRefusesAsync(RepoRef repo, RepoCredential credential, CancellationToken ct)
    {
        using var answer = await _api.GitHubAsync($"/repos/{repo.Path}", credential, ct, TimeSpan.FromSeconds(20));
        return answer.Status == 401;
    }

    /// <summary>
    /// The answer that asks for access. For a GitHub.com repository it offers the one access that reads everything,
    /// with GitHub's own token forms filled in for the owner; for any other host, that host's read-only token.
    /// </summary>
    private Task<JsonResult> AuthAsync(RepoRef repo, string title, string chip, string message, CancellationToken ct,
        bool? ownerIsOrg = null, string? owner = null) =>
        AccessAnswerAsync("auth", repo, title, chip, message, ct, ownerIsOrg, owner);

    /// <summary>
    /// An answer that opens the access panel, now (<c>auth</c>) or once the visitor picks the report that needs it
    /// (<c>choose</c>, with <paramref name="note"/> saying what the check found). Both carry the same panel: title and
    /// message, the token forms filled in for the owner, and who could show the plan and bill.
    /// </summary>
    private async Task<JsonResult> AccessAnswerAsync(string status, RepoRef repo, string title, string chip, string message,
        CancellationToken ct, bool? ownerIsOrg = null, string? owner = null, string? note = null)
    {
        var github = PlanUsageService.Supports(repo);
        owner ??= github ? repo.Path.Split('/')[0] : null;
        // Whether the owner is a person or an organization is public, and decides which token form fits.
        if (github && ownerIsOrg is null && owner is { Length: > 0 }) ownerIsOrg = await _usage.OwnerIsOrgAsync(owner, ct);
        return Json(new
        {
            status,
            title,
            chip,
            message,
            note,
            repo = repo.DisplayName,
            approve = _github.Approval != ApprovalKind.None && repo.Provider == RepoProvider.GitHub,
            github,
            owner,
            org = ownerIsOrg,
            who = github ? WhoCanShow(owner, ownerIsOrg) : null,
            links = github ? GitHubAccess.Links(owner, DateTimeOffset.UtcNow) : null,
            help = TokenHelp(repo),
        });
    }

    /// <summary>
    /// Whose access can show an owner's plan and bill: GitHub shows them to the account itself and, for an
    /// organization, to its owners and billing managers, to nobody else.
    /// </summary>
    internal static string WhoCanShow(string? owner, bool? ownerIsOrg)
    {
        var at = owner is { Length: > 0 } ? "@" + owner : "the owner";
        return ownerIsOrg switch
        {
            true => $"an owner or billing manager of {at}",
            false => at + " themselves",
            null => $"{at} themselves (for an organization, an owner or billing manager)",
        };
    }

    private static object TokenHelp(RepoRef repo) => repo.Provider switch
    {
        RepoProvider.GitHub or RepoProvider.Gist => new
        {
            label = "Fine-grained personal access token",
            url = "https://github.com/settings/personal-access-tokens/new",
            steps = new[]
            {
                "Repository access: Only select repositories, and pick this one.",
                "Permissions: Contents → Read-only. Nothing else.",
                "Expiration: the shortest GitHub offers. Revoke it when your report is ready.",
            },
            username = false,
        },
        RepoProvider.GitLab => new
        {
            label = "Project or personal access token",
            url = $"https://{repo.Host}/-/user_settings/personal_access_tokens",
            steps = new[]
            {
                "Scope: read_repository only.",
                "A project access token (role Reporter) limits it to this one project.",
                "Expiry: tomorrow. Revoke it when your report is ready.",
            },
            username = false,
        },
        RepoProvider.Bitbucket => new
        {
            label = "Repository access token",
            url = $"https://bitbucket.org/{repo.Path}/admin/access-tokens",
            steps = new[]
            {
                "Scope: Repositories → Read only.",
                "Using an app password instead? Enter your Bitbucket user name as well.",
                "Revoke it when your report is ready.",
            },
            username = true,
        },
        RepoProvider.AzureDevOps => new
        {
            label = "Personal access token",
            url = $"https://dev.azure.com/{repo.Path.Split('/')[0]}/_usersSettings/tokens",
            steps = new[]
            {
                "Scopes: Code → Read only.",
                "Expiration: tomorrow. Revoke it when your report is ready.",
            },
            username = false,
        },
        _ => new
        {
            label = "Read-only access token",
            url = (string?)null!,
            steps = new[]
            {
                "Create a token on your git host that can only read this repository.",
                "Enter a user name too if your host needs one.",
                "Revoke it when your report is ready.",
            },
            username = true,
        },
    };

    // ---- a look at plan and usage on its own ----

    /// <summary>
    /// One look, as a report page asks for it to read plan and usage again (with access lent this time, or afresh).
    /// The credential is used for the calls of this request and wiped before the answer leaves. Without one, only
    /// what GitHub shows anyone is read.
    /// </summary>
    private async Task<IActionResult> LookAsync(Intake intake, string? back, CancellationToken ct)
    {
        var repo = intake.Repo;
        if (!PlanUsageService.Supports(repo))
            return Stop("unsupported", $"Plan and usage reads GitHub.com repositories for now; this one is on {repo.ProviderName}. You can still trace it.");

        // One approval on GitHub, one look: the grant is taken here and forgotten.
        if (!intake.Spend()) return Stop("blocked", AlreadyUsed);
        var credential = intake.Credential;
        // A look tells two kinds of access apart: an approval on GitHub, and a token, typed or embedded in the link.
        var mode = intake.Mode == "embedded" ? "token" : intake.Mode;

        try
        {
            var outcome = await _usage.LookAsync(repo, credential, mode, ct);
            switch (outcome.Status)
            {
                case "ready":
                    var look = outcome.Snapshot!;
                    _looks.Put(look);
                    LookCookie.Add(HttpContext, look.OwnerKey);
                    // Back to the report it was asked from, where it now shows; otherwise to the look's own page.
                    return Go(back is not null ? back + "#usage" : Url.Action(nameof(UsageController.Show), "Usage", new { id = look.Id }), "Done. Opening the figures…");
                case "auth":
                    return await AuthAsync(repo, outcome.TokenRefused ? "That access was not enough" : "Lend read access for one look",
                        outcome.TokenRefused ? "not enough access" : "needs access", outcome.Message, ct, outcome.OwnerIsOrg, outcome.Owner);
                default:
                    return Stop("blocked", outcome.Message);
            }
        }
        finally
        {
            credential?.Wipe();
        }
    }
}
