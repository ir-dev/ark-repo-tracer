using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <param name="Url">GitHub's approval page, for the browser to open.</param>
/// <param name="Nonce">For a cookie in the browser that started this: only that browser may finish it.</param>
public sealed record WebStart(string Url, string Nonce);

/// <param name="Outcome">approved | denied | expired | failed</param>
/// <param name="Input">The repository the visitor had asked about, when the return could be matched to its start.</param>
/// <param name="Handle">For "approved": the handle of the grant. Never the token.</param>
/// <param name="Back">The page the visitor left from, when it was not the home page (a report). A path on this host.</param>
public sealed record WebReturn(string Outcome, Purpose Purpose = Purpose.Trace, string? Input = null, string? Handle = null, string? Back = null);

/// <summary>
/// "Authorize with GitHub" in one click: GitHub's OAuth web flow (authorization code, with PKCE). The visitor is sent
/// to github.com, approves, and is sent back to <see cref="CallbackPath"/> with a code, which this host exchanges for
/// a token using the app's client secret. The token goes into <see cref="GitHubGrants"/> like one from the typed code
/// does, so everything after the approval is the same. Enabled only when <c>GitHub:ClientSecret</c> is configured.
/// </summary>
public sealed class GitHubWebFlow
{
    /// <summary>Where GitHub sends the visitor back. Each host's full address of it is registered on the OAuth app.</summary>
    public const string CallbackPath = "/auth/github/callback";

    /// <summary>How long a visitor may spend on github.com before the start is forgotten.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly GitHubOptions _options;
    private readonly IMemoryCache _cache;
    private readonly GitHubGrants _grants;

    public GitHubWebFlow(HttpClient http, IOptions<GitHubOptions> options, IMemoryCache cache)
    {
        _http = http;
        _options = options.Value;
        _cache = cache;
        _grants = new GitHubGrants(cache);
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ark-repo-tracer/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public bool Enabled => _options.RedirectFlow;

    private sealed record Pending(Purpose Purpose, string Input, string Verifier, string Nonce, string RedirectUri, string? Back);

    private static string Random(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Starts an approval. What the visitor asked for is kept here, under a state only their browser is told, and
    /// never travels through GitHub.
    /// </summary>
    /// <param name="input">A credential-free reference to the repository (<see cref="RepoIntake.Reference"/>).</param>
    /// <param name="redirectUri">This host's own address of <see cref="CallbackPath"/>, as registered on the OAuth app.</param>
    /// <param name="back">The page to return to when it is not the home page; the caller has checked it is local.</param>
    public WebStart? Begin(Purpose purpose, string input, string redirectUri, string? back = null)
    {
        if (!Enabled) return null;
        var state = Random(16);
        var nonce = Random(16);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        _cache.Set("ghweb:" + state, new Pending(purpose, input, verifier, nonce, redirectUri, back), Wait);

        var query = new Dictionary<string, string>
        {
            ["client_id"] = _options.OAuthClientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = GitHubAccess.Scopes,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        var url = $"{_options.WebBase}/login/oauth/authorize?" + string.Join('&', query.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        return new WebStart(url, nonce);
    }

    /// <summary>
    /// The visitor is back from GitHub. A state is good for one return, and only in the browser that started it
    /// (<paramref name="nonce"/> is that browser's cookie): a link made from someone else's approval finishes nothing.
    /// </summary>
    public async Task<WebReturn> CompleteAsync(string? state, string? code, string? error, string? nonce, CancellationToken ct)
    {
        if (!ReportStore.IsValidId(state) || !_cache.TryGetValue("ghweb:" + state, out Pending? pending) || pending is null)
            return new WebReturn("expired");
        _cache.Remove("ghweb:" + state);
        if (nonce is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(nonce), Encoding.ASCII.GetBytes(pending.Nonce)))
            return new WebReturn("expired");

        if (!string.IsNullOrEmpty(error)) return new WebReturn(error == "access_denied" ? "denied" : "failed", pending.Purpose, pending.Input, Back: pending.Back);
        if (code is not { Length: > 0 and <= 512 }) return new WebReturn("failed", pending.Purpose, pending.Input, Back: pending.Back);

        using var response = await _http.PostAsync($"{_options.WebBase}/login/oauth/access_token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _options.OAuthClientId,
            ["client_secret"] = _options.ClientSecret.Trim(),
            ["code"] = code,
            ["redirect_uri"] = pending.RedirectUri,
            ["code_verifier"] = pending.Verifier,
        }), ct);
        if (!response.IsSuccessStatusCode) return new WebReturn("failed", pending.Purpose, pending.Input, Back: pending.Back);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("access_token", out var token) || token.GetString() is not { Length: > 0 } value)
            return new WebReturn("failed", pending.Purpose, pending.Input, Back: pending.Back);

        var handle = GitHubGrants.NewHandle();
        _grants.Put(handle, new RepoCredential(null, value), new ResumePoint(pending.Purpose, pending.Input, pending.Back), _options.OAuthClientId);
        return new WebReturn("approved", pending.Purpose, pending.Input, handle, pending.Back);
    }
}
