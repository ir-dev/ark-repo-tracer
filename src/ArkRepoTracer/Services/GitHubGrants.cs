using System.Security.Cryptography;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Caching.Memory;

namespace ArkRepoTracer.Services;

/// <summary>Where a visitor was headed when they left to approve on GitHub, so the page can carry on when they return.</summary>
/// <param name="Back">The page to come back to, when it is not the home page: a report whose plan and usage the visitor
/// asked to read again. Always a path on this host.</param>
public sealed record ResumePoint(Purpose Purpose, string Input, string? Back = null);

/// <summary>
/// The approvals visitors gave on GitHub, each a token held in this host's memory under a random handle for a few
/// minutes, until one trace or one look takes it. Both ways of approving end here: the typed code and the redirect.
/// A browser only ever holds the handle, never the token.
/// </summary>
/// <param name="revoker">Revokes each token at GitHub once its last holder wipes it, where this host can (see
/// <see cref="GitHubTokenRevoker"/>). Null in tests that do not need it.</param>
public sealed class GitHubGrants(IMemoryCache cache, GitHubTokenRevoker? revoker = null)
{
    // Taking a grant is looking and forgetting in one step: two requests holding one handle (a double click, two tabs,
    // a resume racing a click) never both get it.
    private readonly Lock _taking = new();

    /// <summary>How long an approval waits to be used.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);

    public static string NewHandle() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <param name="resume">Set when the visitor comes back through a redirect: what they had asked for.</param>
    /// <param name="clientId">The OAuth app that issued the token, so it can be revoked there after its last use.</param>
    public void Put(string handle, RepoCredential credential, ResumePoint? resume = null, string? clientId = null)
    {
        // Held from now on under a lease: whoever wipes the last copy has the token revoked at GitHub.
        if (revoker?.Lease(clientId) is { } lease && credential.TryGetSecret(out var secret))
        {
            credential.Wipe();
            credential = new RepoCredential(credential.Username, secret, lease);
        }
        var entry = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Keep };
        // An approval nobody used is wiped when it expires (and so revoked), not merely dropped. Taken, it is the
        // taker's to wipe.
        entry.RegisterPostEvictionCallback(static (_, value, reason, _) =>
        {
            if (reason is EvictionReason.Expired or EvictionReason.TokenExpired or EvictionReason.Capacity) (value as RepoCredential)?.Wipe();
        });
        cache.Set("grant:" + handle, credential, entry);
        if (resume is not null) cache.Set("resume:" + handle, resume, Keep);
    }

    /// <summary>Looks at a grant without consuming it (the intake picks the credential before a destination uses it).</summary>
    public RepoCredential? Peek(string? handle) =>
        !string.IsNullOrEmpty(handle) && cache.TryGetValue("grant:" + handle, out RepoCredential? credential) ? credential : null;

    /// <summary>Hands the token to exactly one trace or one look and forgets it. Every other caller gets null.</summary>
    public RepoCredential? Take(string? handle)
    {
        lock (_taking)
        {
            if (Peek(handle) is not { } credential) return null;
            cache.Remove("grant:" + handle);
            cache.Remove("resume:" + handle);
            return credential;
        }
    }

    /// <summary>
    /// What the visitor had asked for before the redirect, told once, and only while the approval is still unused:
    /// the page then starts it without another click.
    /// </summary>
    public ResumePoint? TakeResume(string? handle)
    {
        if (Peek(handle) is null || !cache.TryGetValue("resume:" + handle, out ResumePoint? resume)) return null;
        cache.Remove("resume:" + handle);
        return resume;
    }
}
