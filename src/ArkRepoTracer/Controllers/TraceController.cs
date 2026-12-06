using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Controllers;

public sealed class StartRequest
{
    public string? Input { get; set; }
    public string? Username { get; set; }
    public string? Token { get; set; }
    public string? Grant { get; set; }
}

public sealed record TraceViewModel(string Id, string RepoName, string Provider, bool Private, bool CanCancel);

/// <summary>The three steps before a report exists: understand the input, settle access, run the trace.</summary>
public sealed class TraceController : Controller
{
    private readonly RepoReferenceParser _parser;
    private readonly AccessProbeService _probe;
    private readonly TraceCoordinator _coordinator;
    private readonly GitHubDeviceFlow _device;
    private readonly ReportStore _store;
    private readonly TraceRegistry _registry;
    private readonly TracerOptions _options;
    private readonly ILogger<TraceController> _log;

    public TraceController(RepoReferenceParser parser, AccessProbeService probe, TraceCoordinator coordinator, GitHubDeviceFlow device,
        ReportStore store, TraceRegistry registry, IOptions<TracerOptions> options, ILogger<TraceController> log)
    {
        _parser = parser;
        _probe = probe;
        _coordinator = coordinator;
        _device = device;
        _store = store;
        _registry = registry;
        _options = options.Value;
        _log = log;
    }

    private string ReportUrl(string folder) => Url.Content($"~/{folder}/{ReportAddress.ReportHtml}");

    /// <summary>Step 1, offline: how the pasted text reads. Called as the visitor types; touches no network.</summary>
    [HttpPost("/trace/resolve"), ValidateAntiForgeryToken]
    public IActionResult Resolve([FromForm] string? input)
    {
        var parsed = _parser.Parse(input);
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
        });
    }

    /// <summary>
    /// Steps 2 and 3: check access and, when the repository can be read, queue the trace.
    /// Access is always checked without a credential first, so a token is never used on a repository that is public.
    /// </summary>
    [HttpPost("/trace/start"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public async Task<IActionResult> Start([FromForm] StartRequest request, CancellationToken ct)
    {
        var parsed = _parser.Parse(request.Input);
        if (!parsed.Ok) return Json(new { status = "invalid", message = parsed.Error });
        var repo = parsed.Repo!;

        RepoCredential? credential = null;
        var mode = "public";
        if (!string.IsNullOrWhiteSpace(request.Token) && request.Token.Length <= 4096)
        {
            credential = new RepoCredential(request.Username is { Length: <= 256 } ? request.Username : null, request.Token.Trim());
            mode = "token";
        }
        else if (_device.PeekGrant(request.Grant) is { } granted) { credential = granted; mode = "device"; }
        else if (parsed.EmbeddedCredential is { } embedded) { credential = embedded; mode = "embedded"; }

        var probe = await _probe.ProbeAsync(repo, null, ct);
        var unusedCredential = false;
        if (probe.State == AccessState.Public)
        {
            unusedCredential = credential is not null;
            credential = null;
            mode = "public";
        }
        else if (probe.State is AccessState.AuthRequired or AccessState.NotFound && credential is not null)
        {
            probe = await _probe.ProbeAsync(repo, credential, ct);
        }
        if (probe.Resolved is not null) repo = probe.Resolved;

        if (!probe.CanTrace)
        {
            var needsCredential = probe.State is AccessState.AuthRequired or AccessState.AuthFailed;
            return Json(new
            {
                status = needsCredential ? "auth" : "blocked",
                state = probe.State.ToString(),
                message = probe.Message,
                repo = new { name = repo.DisplayName, provider = repo.ProviderName, host = repo.Host },
                deviceFlow = needsCredential && _device.Enabled && repo.Provider == RepoProvider.GitHub,
                help = needsCredential ? TokenHelp(repo) : null,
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
                return Json(new { status = "started", id = running.Id, url = Url.Action(nameof(Watch), new { id = running.Id }) });
            }

            // Nothing has been pushed since the last report: a second clone would only say the same again.
            if (_store.FindUnchanged(ReportAddress.RepoKey(repo), probe.Refs, TraceEngine.Version, TimeSpan.FromHours(_options.ReuseUnchangedHours)) is { } same)
            {
                _log.LogInformation("{Provider} repository unchanged since {Stamp}: its report is reused", repo.ProviderName, same.Stamp);
                await Note("reused", report: same);
                return Json(new { status = "started", url = ReportUrl(same.Folder), reused = true });
            }
        }

        if (_coordinator.OverBudget(client))
        {
            credential?.Wipe();
            await Note("refused", note: "The visitor's hourly budget of traces was spent.");
            return Json(new { status = "busy", message = "You have started a lot of traces in the last hour. Give it a little while and try again." });
        }

        // The device-flow grant is consumed here: one authorisation, one trace.
        if (mode == "device") _device.TakeGrant(request.Grant);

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
            return Json(new { status = "busy", message = "The harbour is full: too many traces are queued. Try again in a few minutes." });
        }
        OwnerCookie.Add(HttpContext, job.OwnerKey);
        _log.LogInformation("Trace {Id} queued for {Provider} repository ({Mode} access)", job.Id, repo.ProviderName, mode);
        return Json(new { status = "started", id = job.Id, url = Url.Action(nameof(Watch), new { id = job.Id }), unusedCredential });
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

    [HttpGet("/trace/{id}")]
    public IActionResult Watch(string id)
    {
        if (!ReportStore.IsValidId(id)) return NotFound();
        Response.Headers.CacheControl = "no-store";
        var job = _coordinator.Get(id);
        // A finished trace, or one this host has since forgotten, leads to the report it was filed as.
        if ((job is { State: TraceState.Done } ? job.ReportFolder : null) is { } done) return Redirect(ReportUrl(done));
        if (job is null) return _store.FolderOfTrace(id) is { } filed ? Redirect(ReportUrl(filed)) : NotFound();
        return View(new TraceViewModel(job.Id, job.Repo.DisplayName, job.Repo.ProviderName, job.AccessMode != "public",
            CanCancel: OwnerCookie.Read(Request).Contains(job.OwnerKey)));
    }

    [HttpGet("/trace/{id}/status")]
    public IActionResult Status(string id)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ReportStore.IsValidId(id) || _coordinator.Get(id) is not { } job)
            return Json(new { state = "gone", report = _store.FolderOfTrace(id) is { } filed ? ReportUrl(filed) : null });
        return Json(new
        {
            state = job.State.ToString().ToLowerInvariant(),
            error = job.Error,
            queued = job.State == TraceState.Queued ? _coordinator.QueuePosition(job) + 1 : 0,
            elapsed = job.StartedAt is { } s ? (int)((job.FinishedAt ?? DateTimeOffset.UtcNow) - s).TotalSeconds : 0,
            phases = job.Phases.Select(p => new { key = p.Key, label = p.Label, state = p.State, detail = p.Detail, done = p.Done, total = p.Total }),
            report = job is { State: TraceState.Done, ReportFolder: { } folder } ? ReportUrl(folder) : null,
        });
    }

    [HttpPost("/trace/{id}/cancel"), ValidateAntiForgeryToken]
    public IActionResult Cancel(string id)
    {
        // Several visitors may be watching one trace of a public repository. Only the one who started it may stop it.
        if (ReportStore.IsValidId(id) && _coordinator.Get(id) is { State: TraceState.Queued or TraceState.Running } job &&
            OwnerCookie.Read(Request).Contains(job.OwnerKey))
            job.Cancellation.Cancel();
        return Json(new { ok = true });
    }

    // ---- GitHub device flow (only when a client id is configured) ----

    [HttpPost("/auth/github/device"), ValidateAntiForgeryToken, EnableRateLimiting("probe")]
    public async Task<IActionResult> DeviceStart([FromForm] string? purpose, CancellationToken ct)
    {
        if (!_device.Enabled) return NotFound();
        // The plan and usage page needs a little more than a trace: the account's plan and bill as well.
        var start = await _device.StartAsync(ct, purpose == "usage" ? GitHubDeviceFlow.UsageScope : GitHubDeviceFlow.TraceScope);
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
