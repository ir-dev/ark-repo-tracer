using System.Security.Cryptography;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Caching.Memory;

namespace ArkRepoTracer.Services;

/// <summary>Where a visitor was headed when they left to approve on GitHub, so the page can carry on when they return.</summary>
public sealed record ResumePoint(Purpose Purpose, string Input);

/// <summary>
/// The approvals visitors gave on GitHub, each a token held in this host's memory under a random handle for a few
/// minutes, until one trace or one look takes it. Both ways of approving end here: the typed code and the redirect.
/// A browser only ever holds the handle, never the token.
/// </summary>
public sealed class GitHubGrants(IMemoryCache cache)
{
    /// <summary>How long an approval waits to be used.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);

    public static string NewHandle() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <param name="resume">Set when the visitor comes back through a redirect: what they had asked for.</param>
    public void Put(string handle, RepoCredential credential, ResumePoint? resume = null)
    {
        cache.Set("grant:" + handle, credential, Keep);
        if (resume is not null) cache.Set("resume:" + handle, resume, Keep);
    }

    /// <summary>Looks at a grant without consuming it (the intake picks the credential before a destination uses it).</summary>
    public RepoCredential? Peek(string? handle) =>
        !string.IsNullOrEmpty(handle) && cache.TryGetValue("grant:" + handle, out RepoCredential? credential) ? credential : null;

    /// <summary>Hands the token to exactly one trace or one look and forgets it.</summary>
    public RepoCredential? Take(string? handle)
    {
        if (Peek(handle) is not { } credential) return null;
        cache.Remove("grant:" + handle);
        cache.Remove("resume:" + handle);
        return credential;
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
