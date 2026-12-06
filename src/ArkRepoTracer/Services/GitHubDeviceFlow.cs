using System.Security.Cryptography;
using System.Text.Json;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

public sealed record DeviceStart(string Handle, string UserCode, string VerificationUri, int Interval, int ExpiresIn);

/// <param name="State">pending | slow_down | granted | denied | expired | error</param>
public sealed record DevicePoll(string State, string? Message = null);

/// <summary>
/// "Authorize with GitHub" without a redirect or a client secret: GitHub's OAuth device flow.
/// The visitor types a short code on github.com; this host polls and receives a token, which it keeps in memory
/// under a random handle for a few minutes. The browser only ever sees the handle, never the token.
/// Enabled only when <c>GitHub:DeviceFlowClientId</c> is configured.
/// </summary>
public sealed class GitHubDeviceFlow
{
    private readonly HttpClient _http;
    private readonly GitHubOptions _options;
    private readonly IMemoryCache _cache;

    public GitHubDeviceFlow(HttpClient http, IOptions<GitHubOptions> options, IMemoryCache cache)
    {
        _http = http;
        _options = options.Value;
        _cache = cache;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ark-repo-tracer/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_options.DeviceFlowClientId);

    private sealed record Pending(string DeviceCode, DateTimeOffset NextPoll, int Interval);

    /// <summary>What a trace asks for: reading a repository. GitHub has no narrower scope for a private one.</summary>
    public const string TraceScope = "repo";

    /// <summary>
    /// What the plan and usage page asks for: the repository's Actions data (<c>repo</c>), a personal account's plan
    /// and bill (<c>user</c>), and an organization's plan (<c>read:org</c>). Classic scopes are coarse; the page offers a
    /// fine-grained token for anyone who wants to grant only reading.
    /// </summary>
    public const string UsageScope = "repo user read:org";

    public async Task<DeviceStart?> StartAsync(CancellationToken ct, string scope = TraceScope)
    {
        if (!Enabled) return null;
        using var response = await _http.PostAsync($"{_options.WebBase}/login/device/code", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _options.DeviceFlowClientId,
            ["scope"] = scope is TraceScope or UsageScope ? scope : TraceScope,
        }), ct);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (!root.TryGetProperty("device_code", out var device) || !root.TryGetProperty("user_code", out var user)) return null;

        var interval = root.TryGetProperty("interval", out var i) && i.TryGetInt32(out var iv) ? Math.Max(1, iv) : 5;
        var expires = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var ev) ? ev : 900;
        var uri = root.TryGetProperty("verification_uri", out var v) ? v.GetString() : null;
        var handle = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _cache.Set("device:" + handle, new Pending(device.GetString()!, DateTimeOffset.UtcNow.AddSeconds(interval), interval), TimeSpan.FromSeconds(expires));
        return new DeviceStart(handle, user.GetString()!, uri ?? $"{_options.WebBase}/login/device", interval, expires);
    }

    public async Task<DevicePoll> PollAsync(string handle, CancellationToken ct)
    {
        if (_cache.TryGetValue("grant:" + handle, out _)) return new DevicePoll("granted");
        if (!_cache.TryGetValue("device:" + handle, out Pending? pending) || pending is null) return new DevicePoll("expired", "The code has expired. Start again.");
        if (DateTimeOffset.UtcNow < pending.NextPoll) return new DevicePoll("pending");

        using var response = await _http.PostAsync($"{_options.WebBase}/login/oauth/access_token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _options.DeviceFlowClientId,
            ["device_code"] = pending.DeviceCode,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
        }), ct);
        if (!response.IsSuccessStatusCode) return new DevicePoll("error", "GitHub did not answer. Try again.");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;

        if (root.TryGetProperty("access_token", out var token) && token.GetString() is { Length: > 0 } value)
        {
            _cache.Remove("device:" + handle);
            // Ten minutes to start the trace; the grant is taken (and removed) the moment a trace uses it.
            _cache.Set("grant:" + handle, new RepoCredential(null, value), TimeSpan.FromMinutes(10));
            return new DevicePoll("granted");
        }
        var error = root.TryGetProperty("error", out var err) ? err.GetString() : null;
        switch (error)
        {
            case "authorization_pending":
                _cache.Set("device:" + handle, pending with { NextPoll = DateTimeOffset.UtcNow.AddSeconds(pending.Interval) }, TimeSpan.FromMinutes(15));
                return new DevicePoll("pending");
            case "slow_down":
                var slower = pending.Interval + 5;
                _cache.Set("device:" + handle, new Pending(pending.DeviceCode, DateTimeOffset.UtcNow.AddSeconds(slower), slower), TimeSpan.FromMinutes(15));
                return new DevicePoll("slow_down");
            case "access_denied":
                _cache.Remove("device:" + handle);
                return new DevicePoll("denied", "Access was declined on GitHub.");
            case "expired_token":
                _cache.Remove("device:" + handle);
                return new DevicePoll("expired", "The code has expired. Start again.");
            default:
                return new DevicePoll("error", "GitHub refused the request. Check that the OAuth app has the device flow enabled.");
        }
    }

    /// <summary>Hands the token to exactly one trace and forgets it.</summary>
    public RepoCredential? TakeGrant(string? handle)
    {
        if (string.IsNullOrEmpty(handle) || !_cache.TryGetValue("grant:" + handle, out RepoCredential? credential)) return null;
        _cache.Remove("grant:" + handle);
        return credential;
    }

    /// <summary>Looks at a grant without consuming it (the access check runs before the trace starts).</summary>
    public RepoCredential? PeekGrant(string? handle) =>
        !string.IsNullOrEmpty(handle) && _cache.TryGetValue("grant:" + handle, out RepoCredential? credential) ? credential : null;
}
