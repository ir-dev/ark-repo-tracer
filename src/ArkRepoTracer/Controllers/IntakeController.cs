using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Controllers;

/// <summary>The one form: on the home page it leads with a trace, on plan and usage with a look.</summary>
/// <param name="Purpose">Where the form's first button, and the Enter key, lead.</param>
/// <param name="Resume">The visitor is just back from approving on GitHub: the page starts what they had asked for.</param>
public sealed record IntakeModel(Purpose Purpose, ApprovalKind Approval, string? Prefill, bool Resume = false);

/// <summary>The access panel under the form. The script fills it in from the answer to a start; a look opens it filled in.</summary>
/// <param name="OwnerIsOrg">Plan and usage: which checklist to show, an organization's, a person's, or (null) both.</param>
public sealed record AccessPanelModel(Purpose Purpose, ApprovalKind Approval, bool Open = false, bool? OwnerIsOrg = null, string? Owner = null,
    string? Repo = null, string? Title = null, string? Message = null);

/// <summary>
/// The common road, up to the fork. A trace (the ARK score) and a look at plan and usage start the same way: the
/// pasted text is read, the visitor says where they are headed, and a credential is picked if one came along. Then
/// the road forks, because the two need different things from the repository's host.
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
    private readonly TracerOptions _options;
    private readonly ILogger<IntakeController> _log;

    public IntakeController(RepoIntake intake, AccessProbeService probe, TraceCoordinator coordinator, GitHubGrants grants,
        IOptions<GitHubOptions> github, ReportStore store, TraceRegistry registry, PlanUsageService usage, UsageLooks looks,
        IOptions<TracerOptions> options, ILogger<IntakeController> log)
    {
        _intake = intake;
        _probe = probe;
        _coordinator = coordinator;
        _grants = grants;
        _github = github.Value;
        _store = store;
        _registry = registry;
        _usage = usage;
        _looks = looks;
        _options = options.Value;
        _log = log;
    }

    private string ReportUrl(string folder) => Url.Content($"~/{folder}/{ReportAddress.ReportHtml}");

    /// <summary>The road is open: the page moves on to <paramref name="url"/>.</summary>
    private JsonResult Go(string? url, string message) => Json(new { status = "go", url, message });

    /// <param name="status">invalid | unsupported | blocked | busy</param>
    private JsonResult Stop(string status, string? message) => Json(new { status, message });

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
            // Every repository can be traced. Plan and usage reads fewer hosts.
            usage = PlanUsageService.Supports(repo),
        });
    }

    /// <summary>
    /// The common steps, then the fork. Whichever way it goes, the answer has one shape: <c>go</c> with the page to
    /// open, <c>auth</c> with what to lend, or a refusal (<c>invalid</c>, <c>unsupported</c>, <c>blocked</c>, <c>busy</c>).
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
                Purpose.Usage => await LookAsync(intake, ct),
                _ => await TraceAsync(intake, ct),
            };
        }
        finally
        {
            // Nothing is left when a trace or a look took it; an approval that was not needed ends here.
            if (returned is not null) _grants.Take(returned)?.Wipe();
        }
    }

    // ---- the fork: a trace ----

    /// <summary>
    /// Checks access and, when the repository can be read, queues the trace.
    /// Access is always checked without a credential first, so a token is never used on a repository that is public.
    /// </summary>
    private async Task<IActionResult> TraceAsync(Intake intake, CancellationToken ct)
    {
        var repo = intake.Repo;
        var credential = intake.Credential;

        var probe = await _probe.ProbeAsync(repo, null, ct);
        var unusedCredential = false;
        if (probe.State == AccessState.Public)
        {
            unusedCredential = credential is not null;
            credential = null;
        }
        else if (probe.State is AccessState.AuthRequired or AccessState.NotFound && credential is not null)
        {
            probe = await _probe.ProbeAsync(repo, credential, ct);
        }
        if (probe.Resolved is not null) repo = probe.Resolved;
        var mode = credential is null ? "public" : intake.Mode;

        if (!probe.CanTrace)
        {
            if (probe.State is not (AccessState.AuthRequired or AccessState.AuthFailed)) return Stop("blocked", probe.Message);
            return Json(new
            {
                status = "auth",
                title = probe.State == AccessState.AuthFailed ? "That credential was not accepted" : $"{repo.DisplayName} needs your permission",
                chip = "needs access",
                message = probe.Message,
                repo = repo.DisplayName,
                approve = _github.Approval != ApprovalKind.None && repo.Provider == RepoProvider.GitHub,
                help = TokenHelp(repo),
            });
        }

        var client = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        // From here on the repository can be read, so the request is one for the host's record: which repository,
        // public or private, when, and from which address and browser. The repository's key is made on first sight.
        var isPrivate = credential is not null;
        var who = ClientInfo.Of(HttpContext);
        var repoId = await _registry.RepoIdAsync(repo, isPrivate);
        Task Note(string outcome, string? traceId = null, ReportCard? report = null, string? note = null) =>
            _registry.RecordAsync(repo, repoId, isPrivate, mode, who, outcome, traceId, report, note);

        if (credential is null)
        {
            // Already being traced, by this visitor or another: watch that trace. The repository is not cloned twice.
            if (_coordinator.FindActive(repo) is { } running)
            {
                await Note("joined", running.Id);
                return Go(Url.Action(nameof(TraceController.Watch), "Trace", new { id = running.Id }), "Access settled. Starting the trace…");
            }

            // Nothing has been pushed since the last report: a second clone would only say the same again.
            if (_store.FindUnchanged(ReportAddress.RepoKey(repo), probe.Refs, TraceEngine.Version, TimeSpan.FromHours(_options.ReuseUnchangedHours)) is { } same)
            {
                _log.LogInformation("{Provider} repository unchanged since {Stamp}: its report is reused", repo.ProviderName, same.Stamp);
                await Note("reused", report: same);
                return Go(ReportUrl(same.Folder), "Nothing has been pushed since this repository was last traced. Opening that report…");
            }
        }

        // The approval on GitHub is spent from here on, whether the trace is queued or turned away: one
        // authorisation, one trace.
        if (mode == "device") intake.Spend();

        if (_coordinator.OverBudget(client))
        {
            credential?.Wipe();
            await Note("refused", note: "The visitor's hourly budget of traces was spent.");
            return Stop("busy", "You have started a lot of traces in the last hour. Give it a little while and try again.");
        }

        var job = new TraceJob { Repo = repo, Probe = probe, Credential = credential, AccessMode = mode, ClientKey = client, RepoId = repoId };
        job.Log(mode switch
        {
            "public" => "Access checked: the repository is public. No credential was asked for" + (unusedCredential ? "; the one supplied was not used and was discarded." : "."),
            "device" => "Access checked: private. You authorised this host on GitHub; the token is held in memory for this trace only.",
            "embedded" => "Access checked: private. The credential embedded in the pasted link is held in memory for this trace only.",
            _ => "Access checked: private. The token you lent is held in memory for this trace only.",
        });
        // Written down before the trace is queued: a trace can end the moment a worker takes it up, and the end
        // has to find its row.
        await Note("queued", job.Id);
        if (!_coordinator.TryEnqueue(job))
        {
            credential?.Wipe();
            await _registry.FinishAsync(job, refusedBecause: "The queue of traces was full.");
            return Stop("busy", "The harbour is full: too many traces are queued. Try again in a few minutes.");
        }
        OwnerCookie.Add(HttpContext, job.OwnerKey);
        _log.LogInformation("Trace {Id} queued for {Provider} repository ({Mode} access)", job.Id, repo.ProviderName, mode);
        return Go(Url.Action(nameof(TraceController.Watch), "Trace", new { id = job.Id }), "Access settled. Starting the trace…");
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

    // ---- the fork: a look at plan and usage ----

    /// <summary>
    /// One look. The credential is used for the calls of this request and wiped before the answer leaves. Without
    /// one, only what GitHub shows anyone is read.
    /// </summary>
    private async Task<IActionResult> LookAsync(Intake intake, CancellationToken ct)
    {
        var repo = intake.Repo;
        if (!PlanUsageService.Supports(repo))
            return Stop("unsupported", $"Plan and usage reads GitHub.com repositories for now; this one is on {repo.ProviderName}. You can still trace it.");

        // One approval on GitHub, one look: the grant is taken here and forgotten.
        intake.Spend();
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
                    return Go(Url.Action(nameof(UsageController.Show), "Usage", new { id = look.Id }), "Done. Opening the figures…");
                case "auth":
                    return Json(new
                    {
                        status = "auth",
                        title = outcome.TokenRefused ? "That access was not enough" : "Lend read access for one look",
                        chip = outcome.TokenRefused ? "not enough access" : "needs access",
                        message = outcome.Message,
                        repo = repo.DisplayName,
                        approve = _github.Approval != ApprovalKind.None,
                        owner = outcome.Owner,
                        org = outcome.OwnerIsOrg,
                        links = new
                        {
                            user = PlanUsageService.TokenFormUrl(false, outcome.Owner, DateTimeOffset.UtcNow),
                            org = PlanUsageService.TokenFormUrl(true, outcome.Owner, DateTimeOffset.UtcNow),
                        },
                    });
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
