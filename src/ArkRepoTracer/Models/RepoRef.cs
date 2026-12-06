namespace ArkRepoTracer.Models;

public enum RepoProvider { GitHub, GitLab, Bitbucket, AzureDevOps, Gist, Generic, Local }

/// <summary>A repository reference after the pasted text has been understood. Never carries a credential.</summary>
public sealed record RepoRef
{
    public required RepoProvider Provider { get; init; }
    public required string Host { get; init; }

    /// <summary>The path on the host: <c>owner/repo</c>, <c>group/sub/repo</c>, <c>org/project/_git/repo</c>.</summary>
    public required string Path { get; init; }

    /// <summary>Credential-free URL git clones from.</summary>
    public required string CloneUrl { get; init; }

    public required string WebUrl { get; init; }

    /// <summary>Branch named in the pasted text (a /tree/x link, <c>-b x</c>, <c>owner/repo@x</c>), if any.</summary>
    public string? Branch { get; init; }

    /// <summary>A GitHub numeric repository id that still has to be resolved to owner/repo.</summary>
    public long? NumericId { get; init; }

    public string ProviderName => Provider switch
    {
        RepoProvider.GitHub => "GitHub",
        RepoProvider.GitLab => "GitLab",
        RepoProvider.Bitbucket => "Bitbucket",
        RepoProvider.AzureDevOps => "Azure DevOps",
        RepoProvider.Gist => "GitHub Gist",
        RepoProvider.Local => "Local repository",
        _ => Host,
    };

    public string DisplayName => NumericId is { } id && Path.Length == 0 ? $"repository #{id}" : Path;
}

/// <summary>A credential the visitor lent for one trace. Held in memory only; never logged or stored.</summary>
/// <summary>
/// The holders of one secret: a credential and its copies (<see cref="RepoCredential.Copy"/>). When the last of them
/// is wiped, the secret is handed to <paramref name="onLastRelease"/> once, which revokes it where it was issued.
/// </summary>
public sealed class CredentialLease(Action<string> onLastRelease)
{
    private int _holders = 1;

    internal void Add() => Interlocked.Increment(ref _holders);

    internal void Release(string secret)
    {
        if (Interlocked.Decrement(ref _holders) == 0) onLastRelease(secret);
    }
}

public sealed class RepoCredential
{
    public string? Username { get; }
    // Read and wiped from different threads (a request, a trace, a look): every read takes it once.
    private string? _secret;
    private readonly CredentialLease? _lease;

    public RepoCredential(string? username, string secret, CredentialLease? lease = null)
    {
        Username = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        _secret = secret;
        _lease = lease;
    }

    public string Secret => Volatile.Read(ref _secret) ?? throw new InvalidOperationException("The credential has already been wiped.");
    public bool IsWiped => Volatile.Read(ref _secret) is null;

    /// <summary>Whether the secret is revoked where it was issued once every holder has wiped it.</summary>
    public bool Revokes => _lease is not null;

    /// <summary>Forgets the secret. The last holder of a leased secret to do so has it revoked.</summary>
    public void Wipe()
    {
        if (Interlocked.Exchange(ref _secret, null) is { } secret) _lease?.Release(secret);
    }

    /// <summary>The secret, read once: false when the credential has been wiped, even a moment ago.</summary>
    public bool TryGetSecret([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? secret)
    {
        secret = Volatile.Read(ref _secret);
        return secret is not null;
    }

    /// <summary>
    /// A second holder of the same secret, for a use that ends on its own clock (the look at plan and usage beside a
    /// trace), so each holder wipes its own copy and neither can wipe it from under the other. Null once wiped.
    /// </summary>
    public RepoCredential? Copy()
    {
        if (!TryGetSecret(out var secret)) return null;
        _lease?.Add();
        return new RepoCredential(Username, secret, _lease);
    }

    public override string ToString() => "RepoCredential(***)";
}

public sealed record ParseOutcome
{
    public RepoRef? Repo { get; init; }
    public string? Error { get; init; }

    /// <summary>A credential that was embedded in the pasted URL (<c>https://user:token@host/…</c>).</summary>
    public RepoCredential? EmbeddedCredential { get; init; }

    /// <summary>Plain-language notes on how the input was read.</summary>
    public List<string> Notes { get; init; } = [];

    public bool Ok => Repo is not null;
}

public enum AccessState
{
    Public,          // readable with no credential
    Authorized,      // readable with the credential supplied
    AuthRequired,    // exists-or-private: the host wants a credential
    AuthFailed,      // a credential was supplied and the host rejected it
    NotFound,
    Unreachable,
    Blocked,         // refused by policy (private network, protocol)
    Empty,           // reachable but has no commits
}

public sealed record AccessProbe
{
    public required AccessState State { get; init; }
    public required string Message { get; init; }
    public string? DefaultBranch { get; init; }
    public string? HeadSha { get; init; }
    public int Branches { get; init; }
    public int Tags { get; init; }

    /// <summary>A fingerprint of every branch and tag the host listed. It changes when anything is pushed, moved or deleted.</summary>
    public string? Refs { get; init; }

    public RepoMeta? Meta { get; init; }

    /// <summary>The reference after id resolution or a redirect, when it changed.</summary>
    public RepoRef? Resolved { get; init; }

    public bool CanTrace => State is AccessState.Public or AccessState.Authorized;
}

/// <summary>What the hosting provider says about the repository (best effort; all optional).</summary>
public sealed record RepoMeta
{
    public string? Description { get; init; }
    public bool? IsPrivate { get; init; }
    public bool IsFork { get; init; }
    public bool IsArchived { get; init; }
    public int? Stars { get; init; }
    public int? Forks { get; init; }
    public int? OpenIssues { get; init; }
    public string? License { get; init; }
    public string? PrimaryLanguage { get; init; }
    public string? Homepage { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? PushedAt { get; init; }
    public List<string> Topics { get; init; } = [];
    public string? FullName { get; init; }
    public string? DefaultBranch { get; init; }
}
