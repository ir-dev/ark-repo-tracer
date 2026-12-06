using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;

namespace ArkRepoTracer.Controllers;

public sealed record TraceViewModel(string Id, string RepoName, string Provider, bool Private, bool CanCancel);

/// <summary>A trace once it is queued: the page that watches it, its status, and stopping it. It is started by the intake.</summary>
public sealed class TraceController : Controller
{
    private readonly TraceCoordinator _coordinator;
    private readonly ReportStore _store;

    public TraceController(TraceCoordinator coordinator, ReportStore store)
    {
        _coordinator = coordinator;
        _store = store;
    }

    private string ReportUrl(string folder) => Url.Content($"~/{folder}/{ReportAddress.ReportHtml}");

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
        {
            job.Cancellation.Cancel();
            // A trace still waiting in the queue drops the access it was lent now, not when a worker takes it up.
            if (job.State == TraceState.Queued) job.Credential?.Wipe();
        }
        return Json(new { ok = true });
    }
}
