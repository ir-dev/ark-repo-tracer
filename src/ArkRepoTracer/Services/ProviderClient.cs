using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>One answer from a provider's API, with what it said about the caller's access. Dispose it to free the body.</summary>
/// <param name="Status">The HTTP status, or <see cref="NotAsked"/> when the call was not made (the host asked for room, or did not answer).</param>
/// <param name="Doc">The body, when it was a success (or an earlier answer that still stands).</param>
/// <param name="AcceptedPermissions">GitHub's <c>X-Accepted-GitHub-Permissions</c>: what a fine-grained token needs for this call.</param>
/// <param name="OAuthScopes">GitHub's <c>X-OAuth-Scopes</c>: the scopes a classic token or OAuth grant carries.</param>
/// <param name="TokenExpires">GitHub's <c>github-authentication-token-expiration</c>, as sent.</param>
/// <param name="Rate">The rate-limit window the call was counted against.</param>
/// <param name="Message">The host's own words, from the body of a refusal.</param>
public sealed record ApiAnswer(int Status, JsonDocument? Doc, string? AcceptedPermissions = null, string? OAuthScopes = null,
    string? TokenExpires = null, RateWindow? Rate = null, string? Message = null) : IDisposable
{
    public const int NotAsked = 0;
    public bool Ok => Doc is not null;
    public void Dispose() => Doc?.Dispose();
}

/// <summary>A rate-limit window as the host reported it on an answer.</summary>
public sealed record RateWindow(long Limit, long Remaining, long Used, DateTimeOffset Reset, string? Resource)
{
    public static RateWindow? Of(HttpResponseMessage response)
    {
        long? N(string name) => response.Headers.TryGetValues(name, out var v) &&
                                long.TryParse(v.FirstOrDefault(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
        if (N("x-ratelimit-limit") is not { } limit || N("x-ratelimit-remaining") is not { } remaining) return null;
        var reset = N("x-ratelimit-reset") is { } r ? DateTimeOffset.FromUnixTimeSeconds(r) : DateTimeOffset.UtcNow.AddHours(1);
        return new RateWindow(limit, remaining, N("x-ratelimit-used") ?? limit - remaining, reset,
            response.Headers.TryGetValues("x-ratelimit-resource", out var res) ? res.FirstOrDefault() : null);
    }
}

/// <summary>
/// Best-effort calls to the hosting provider's REST API: repository facts and recent CI runs. Every method returns
/// null when the provider does not answer; a trace never fails because of this class.
/// A trace makes two calls here however long the history is (the repository's facts, its last hundred CI runs);
/// commits are never read through an API, they come from the one clone.
/// </summary>
public sealed class ProviderClient
{
    /// <summary>An answer is used as it is for this long. After that the host is asked whether it has changed, not for the whole of it again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    private const int MaxBodyBytes = 16 * 1024 * 1024, MaxKeptBytes = 256 * 1024;

    private sealed record Kept(string ETag, byte[] Body, DateTimeOffset At);

    private readonly HttpClient _http;
    private readonly GitHubOptions _gitHub;
    private readonly HostGate _gate;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ProviderClient> _log;

    public ProviderClient(HttpClient http, IOptions<GitHubOptions> gitHub, HostGate gate, IMemoryCache cache, ILogger<ProviderClient> log)
    {
        _http = http;
        _gitHub = gitHub.Value;
        _gate = gate;
        _cache = cache;
        _log = log;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ark-repo-tracer", "1.0"));
    }

    /// <summary>
    /// One GET, made the way the hosts ask API clients to behave: in turn (never two at once to one host), not
    /// at all while the host has asked for room, never retried, and as a conditional request when an earlier
    /// answer is still held, so an unchanged answer costs the host a 304 with no body (and, on GitHub, nothing
    /// from the rate limit when the call is authorised).
    /// </summary>
    /// <param name="lent">The bearer is a visitor's credential. Nothing fetched with one is kept after the call.</param>
    /// <param name="patience">How long to wait for this host's turn. Null is the short wait of a visitor on a page.</param>
    private async Task<JsonDocument?> GetJsonAsync(string url, string? bearer, bool lent, CancellationToken ct, string? accept = null, TimeSpan? patience = null) =>
        (await GetAsync(url, bearer, lent, ct, accept, patience)).Doc;

    /// <summary>The same GET as <see cref="GetJsonAsync"/>, with the status and what the host said about the caller's access.</summary>
    private async Task<ApiAnswer> GetAsync(string url, string? bearer, bool lent, CancellationToken ct, string? accept = null, TimeSpan? patience = null)
    {
        var host = new Uri(url).Host;
        var key = lent ? null : $"api:{(bearer is null ? "anon" : "host")}:{url}";
        var kept = key is not null && _cache.TryGetValue(key, out Kept? found) ? found : null;
        if (kept is not null && _gate.Now - kept.At < Fresh) return new ApiAnswer(200, JsonDocument.Parse(kept.Body));

        try
        {
            using var turn = await _gate.CallAsync(host, own: !lent, ct, patience);
            // The host asked to be left alone. What is already known is better than asking anyway.
            if (turn is null) return new ApiAnswer(kept is null ? ApiAnswer.NotAsked : 200, kept is null ? null : JsonDocument.Parse(kept.Body));

            // Redirects are not followed automatically (the handler is configured that way). A renamed repository
            // redirects within the same host; that single hop is followed by hand, anything else is dropped.
            for (var hop = 0; hop < 2; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd(accept ?? "application/json");
                if (accept == GitHubJson) request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                if (!string.IsNullOrEmpty(bearer)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (kept is not null) request.Headers.TryAddWithoutValidation("If-None-Match", kept.ETag);

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var status = (int)response.StatusCode;
                // The start of a refusal says why. GitHub's secondary limits arrive as a plain 403, and only the
                // message tells them from "forbidden".
                var refusal = status >= 400 ? Encoding.UTF8.GetString(await ReadAsync(response, 4096, cut: true, ct) ?? []) : "";
                var limited = status is 403 or 429 && refusal.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                _gate.Observe(host, own: !lent, response, limited);
                ApiAnswer Answer(JsonDocument? doc) => new(status, doc, Header(response, "X-Accepted-GitHub-Permissions"),
                    Header(response, "X-OAuth-Scopes"), Header(response, "github-authentication-token-expiration"), RateWindow.Of(response),
                    status >= 400 ? MessageOf(refusal) : null);

                if (status is 301 or 302 or 307 or 308 && hop == 0 && response.Headers.Location is { IsAbsoluteUri: true } to &&
                    to.Scheme == Uri.UriSchemeHttps && to.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
                {
                    url = to.AbsoluteUri;
                    continue;
                }
                if (status == 304 && kept is not null)
                {
                    _cache.Set(key!, kept with { At = _gate.Now }, TimeSpan.FromHours(6));
                    return Answer(JsonDocument.Parse(kept.Body)) with { Status = 200 };
                }
                // Turned away for asking too often: the earlier answer still stands. Any other refusal is an answer.
                if (status is 403 or 429 && (limited || _gate.Resting(host, own: !lent) is not null) && kept is not null) return Answer(JsonDocument.Parse(kept.Body));
                if (!response.IsSuccessStatusCode) return Answer(null);

                if (await ReadAsync(response, MaxBodyBytes, cut: false, ct) is not { } body) return Answer(null);
                var doc = JsonDocument.Parse(body);
                if (key is not null && response.Headers.ETag is { } etag && body.Length <= MaxKeptBytes)
                    _cache.Set(key, new Kept(etag.ToString(), body, _gate.Now), TimeSpan.FromHours(6));
                return Answer(doc);
            }
            return new ApiAnswer(ApiAnswer.NotAsked, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            _log.LogDebug("Provider call failed: {Error}", ex.Message);
            return new ApiAnswer(ApiAnswer.NotAsked, null);
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? NullIfEmpty(string.Join(", ", values)) : null;

    /// <summary>The "message" of a JSON refusal, short and on one line. Null when the body is not one.</summary>
    private static string? MessageOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && Str(doc.RootElement, "message") is { } m
                ? (m.Length > 200 ? m[..200] + "…" : m).ReplaceLineEndings(" ")
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// A GET on the GitHub API, for a caller that has to know why an answer was refused (the plan and usage page).
    /// With a visitor's credential nothing is kept. Without one, the host's metadata token (if any) is used, so the
    /// caller must show nothing from a repository that turns out to be private.
    /// </summary>
    public Task<ApiAnswer> GitHubAsync(string pathAndQuery, RepoCredential? credential, CancellationToken ct, TimeSpan? patience = null) =>
        As(credential, HostGitHubToken, out var bearer, out var lent)
            ? GetAsync(_gitHub.ApiBase + pathAndQuery, bearer, lent, ct, GitHubJson, patience)
            : Task.FromResult(new ApiAnswer(ApiAnswer.NotAsked, null));

    /// <summary>The body, up to <paramref name="max"/> bytes. A longer one is cut there, or refused (null).</summary>
    private static async Task<byte[]?> ReadAsync(HttpResponseMessage response, int max, bool cut, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) return cut ? buffer.ToArray() : null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private const string GitHubJson = "application/vnd.github+json";

    /// <summary>A running trace can stand in line for a host far longer than a visitor looking at a page.</summary>
    private static readonly TimeSpan InTheBackground = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Who a call is made as. Without a credential: anonymously, or, on GitHub, as this host's optional metadata token.
    /// With a visitor's credential: as the visitor, and only while the credential lasts. One that has been wiped stops
    /// the call (false). It never falls back to the host's token, which could see what the visitor could not, and
    /// whose answers would then be taken for the visitor's.
    /// </summary>
    private static bool As(RepoCredential? credential, string? hostToken, out string? bearer, out bool lent)
    {
        lent = credential is not null;
        if (credential is null)
        {
            bearer = hostToken;
            return true;
        }
        return credential.TryGetSecret(out bearer);
    }

    private string? HostGitHubToken => NullIfEmpty(_gitHub.ApiToken);

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public async Task<RepoRef?> ResolveGitHubIdAsync(long id, RepoCredential? credential, CancellationToken ct)
    {
        if (!As(credential, HostGitHubToken, out var bearer, out var lent)) return null;
        using var doc = await GetJsonAsync($"{_gitHub.ApiBase}/repositories/{id}", bearer, lent, ct, GitHubJson);
        if (doc is null || !doc.RootElement.TryGetProperty("full_name", out var fullName)) return null;
        // Read without the visitor's access, the answer may have come through this host's own token. A private
        // repository seen that way is not named: to this visitor it is an id GitHub does not show.
        if (!lent && Bool(doc.RootElement, "private") != false) return null;
        var name = fullName.GetString();
        if (string.IsNullOrEmpty(name) || name.Count(c => c == '/') != 1) return null;
        return new RepoRef
        {
            Provider = RepoProvider.GitHub, Host = "github.com", Path = name,
            CloneUrl = $"https://github.com/{name}.git", WebUrl = $"https://github.com/{name}",
        };
    }

    public async Task<RepoMeta?> GetMetaAsync(RepoRef repo, RepoCredential? credential, CancellationToken ct)
    {
        switch (repo.Provider)
        {
            case RepoProvider.GitHub:
            {
                if (!As(credential, HostGitHubToken, out var bearer, out var lent)) return null;
                using var doc = await GetJsonAsync($"{_gitHub.ApiBase}/repos/{repo.Path}", bearer, lent, ct, GitHubJson);
                if (doc is null) return null;
                var r = doc.RootElement;
                return new RepoMeta
                {
                    FullName = Str(r, "full_name"),
                    Description = Str(r, "description"),
                    IsPrivate = Bool(r, "private"),
                    IsFork = Bool(r, "fork") ?? false,
                    IsArchived = Bool(r, "archived") ?? false,
                    Stars = Int(r, "stargazers_count"),
                    Forks = Int(r, "forks_count"),
                    OpenIssues = Int(r, "open_issues_count"),
                    License = r.TryGetProperty("license", out var lic) && lic.ValueKind == JsonValueKind.Object ? Str(lic, "spdx_id") : null,
                    PrimaryLanguage = Str(r, "language"),
                    Homepage = Str(r, "homepage"),
                    CreatedAt = Date(r, "created_at"),
                    PushedAt = Date(r, "pushed_at"),
                    DefaultBranch = Str(r, "default_branch"),
                    Topics = r.TryGetProperty("topics", out var topics) && topics.ValueKind == JsonValueKind.Array
                        ? topics.EnumerateArray().Select(t => t.GetString() ?? "").Where(t => t.Length > 0).Take(12).ToList()
                        : [],
                };
            }
            case RepoProvider.GitLab:
            {
                if (!As(credential, null, out var bearer, out var lent)) return null;
                using var doc = await GetJsonAsync($"https://{repo.Host}/api/v4/projects/{Uri.EscapeDataString(repo.Path)}?license=true", bearer, lent, ct);
                if (doc is null) return null;
                var r = doc.RootElement;
                return new RepoMeta
                {
                    FullName = Str(r, "path_with_namespace"),
                    Description = Str(r, "description"),
                    IsPrivate = Str(r, "visibility") is { } v ? v != "public" : null,
                    IsFork = r.TryGetProperty("forked_from_project", out _),
                    IsArchived = Bool(r, "archived") ?? false,
                    Stars = Int(r, "star_count"),
                    Forks = Int(r, "forks_count"),
                    OpenIssues = Int(r, "open_issues_count"),
                    License = r.TryGetProperty("license", out var lic) && lic.ValueKind == JsonValueKind.Object ? Str(lic, "nickname") ?? Str(lic, "name") : null,
                    CreatedAt = Date(r, "created_at"),
                    PushedAt = Date(r, "last_activity_at"),
                    DefaultBranch = Str(r, "default_branch"),
                    Topics = r.TryGetProperty("topics", out var topics) && topics.ValueKind == JsonValueKind.Array
                        ? topics.EnumerateArray().Select(t => t.GetString() ?? "").Where(t => t.Length > 0).Take(12).ToList()
                        : [],
                };
            }
            default:
                return null;
        }
    }

    /// <summary>The last hundred CI runs, straight from the provider (GitHub Actions or GitLab pipelines).</summary>
    public async Task<CiSignals?> GetCiRunsAsync(RepoRef repo, RepoCredential? credential, CancellationToken ct)
    {
        var runs = new List<(string Workflow, string Outcome, double? Minutes)>();
        if (repo.Provider == RepoProvider.GitHub)
        {
            if (!As(credential, HostGitHubToken, out var bearer, out var lent)) return null;
            using var doc = await GetJsonAsync($"{_gitHub.ApiBase}/repos/{repo.Path}/actions/runs?per_page=100&exclude_pull_requests=true",
                bearer, lent, ct, GitHubJson, InTheBackground);
            if (doc is null || !doc.RootElement.TryGetProperty("workflow_runs", out var list)) return null;
            // Judge the pipeline by runs that built a change. Housekeeping on a timer (stale-issue lockers and the
            // like) always passes in seconds and would drown them out, so it only counts when there is nothing else.
            var all = list.EnumerateArray().Where(run => Str(run, "status") == "completed").ToList();
            var built = all.Where(run => Str(run, "event") is "push" or "pull_request" or "pull_request_target" or "merge_group" or "release" or "workflow_dispatch").ToList();
            foreach (var run in built.Count >= 5 ? built : all)
            {
                var outcome = Str(run, "conclusion") switch
                {
                    "success" => "success",
                    "failure" or "timed_out" or "startup_failure" => "failure",
                    "cancelled" => "cancelled",
                    _ => "other",
                };
                double? minutes = Date(run, "run_started_at") is { } s && Date(run, "updated_at") is { } e && e > s ? (e - s).TotalMinutes : null;
                runs.Add((Str(run, "name") ?? "workflow", outcome, minutes));
            }
        }
        else if (repo.Provider == RepoProvider.GitLab)
        {
            if (!As(credential, null, out var bearer, out var lent)) return null;
            using var doc = await GetJsonAsync($"https://{repo.Host}/api/v4/projects/{Uri.EscapeDataString(repo.Path)}/pipelines?per_page=100", bearer, lent, ct, patience: InTheBackground);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var run in doc.RootElement.EnumerateArray())
            {
                var outcome = Str(run, "status") switch
                {
                    "success" => "success",
                    "failed" => "failure",
                    "canceled" => "cancelled",
                    "running" or "pending" or "created" or "waiting_for_resource" or "preparing" or "scheduled" => null,
                    _ => "other",
                };
                if (outcome is null) continue;
                double? minutes = Date(run, "created_at") is { } s && Date(run, "updated_at") is { } e && e > s ? (e - s).TotalMinutes : null;
                runs.Add((Str(run, "source") ?? "pipeline", outcome, minutes));
            }
        }
        else return null;

        // The host answered, with nothing to judge: CI that has not completed a run.
        if (runs.Count == 0)
            return new CiSignals { Unread = repo.Provider == RepoProvider.GitHub ? "GitHub reports no completed workflow runs" : "GitLab reports no finished pipelines" };
        var decided = runs.Where(r => r.Outcome is "success" or "failure").ToList();
        // Runs, but none that passed or failed (all skipped, cancelled, neutral, waiting for approval, or manual): nothing
        // says how often the pipeline fails, so the success rate is unknown, never 0%.
        if (decided.Count == 0)
            return new CiSignals
            {
                Unread = (repo.Provider == RepoProvider.GitHub ? "GitHub" : "GitLab") + $" reports {runs.Count} finished run{(runs.Count == 1 ? "" : "s")}, none of which passed or failed (skipped, cancelled or waiting)",
            };
        var durations = runs.Where(r => r.Minutes is > 0 and < 24 * 60).Select(r => r.Minutes!.Value).OrderBy(m => m).ToList();
        return new CiSignals
        {
            RunsAvailable = true,
            Runs = runs.Count,
            SuccessPct = 100.0 * decided.Count(r => r.Outcome == "success") / decided.Count,
            FailurePct = 100.0 * decided.Count(r => r.Outcome == "failure") / decided.Count,
            MedianMinutes = durations.Count == 0 ? null : Math.Round(durations[durations.Count / 2], 1),
            Recent = runs.Select(r => r.Outcome).Take(60).ToList(),
            Workflows = runs.GroupBy(r => r.Workflow)
                .Select(g =>
                {
                    var d = g.Where(r => r.Outcome is "success" or "failure").ToList();
                    return new WorkflowPoint(g.Key, g.Count(), d.Count == 0 ? 0 : Math.Round(100.0 * d.Count(r => r.Outcome == "success") / d.Count, 1), g.First().Outcome);
                })
                .OrderByDescending(w => w.Runs).Take(12).ToList(),
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? NullIfEmpty(v.GetString()) : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
