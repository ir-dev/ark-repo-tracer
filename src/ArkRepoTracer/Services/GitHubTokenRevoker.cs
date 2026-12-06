using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>
/// Revokes at GitHub a token a visitor's approval gave this host, once this host is done with it: wiping the token
/// from memory ends this host's copy, and this ends the token itself, so even a copy this host never knew about is
/// worthless from then on. GitHub allows it only to the OAuth app that issued the token, with its client secret: so
/// tokens of the redirect approval, and of the typed-code approval when it is the same app. Without a secret the
/// approval page says the token stays valid until the visitor revokes the approval on GitHub.
/// <para>One call to api.github.com, and nothing else: the token is sent only there, where it came from.</para>
/// </summary>
public sealed class GitHubTokenRevoker
{
    private readonly HttpClient _http;
    private readonly GitHubOptions _gitHub;
    private readonly ILogger<GitHubTokenRevoker> _log;

    public GitHubTokenRevoker(HttpClient http, IOptions<GitHubOptions> gitHub, ILogger<GitHubTokenRevoker> log)
    {
        _http = http;
        _gitHub = gitHub.Value;
        _log = log;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ark-repo-tracer", "1.0"));
    }

    /// <summary>Whether a token issued to <paramref name="clientId"/> can be revoked by this host.</summary>
    public bool CanRevoke(string? clientId) =>
        _gitHub.RedirectFlow && !string.IsNullOrWhiteSpace(clientId) && clientId.Trim() == _gitHub.OAuthClientId;

    /// <summary>A lease that revokes the token when its last holder wipes it, or null when this host cannot revoke it.</summary>
    public CredentialLease? Lease(string? clientId) =>
        CanRevoke(clientId) ? new CredentialLease(token => _ = RevokeAsync(token)) : null;

    /// <summary>Revokes one token. True when GitHub revoked it, or no longer knew it.</summary>
    public async Task<bool> RevokeAsync(string token, CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete,
                $"{_gitHub.ApiBase}/applications/{Uri.EscapeDataString(_gitHub.OAuthClientId)}/token")
            {
                Content = JsonContent.Create(new { access_token = token }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_gitHub.OAuthClientId}:{_gitHub.ClientSecret}")));
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            using var response = await _http.SendAsync(request, ct);
            var revoked = response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound;
            if (revoked) _log.LogInformation("A visitor's GitHub token was revoked at GitHub after its last use");
            else _log.LogWarning("GitHub did not revoke a visitor's token after its last use: {Status}", (int)response.StatusCode);
            return revoked;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            _log.LogWarning("A visitor's GitHub token could not be revoked: {Error}", ex.GetType().Name);
            return false;
        }
    }
}
