using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>
/// Step two of a trace: decide whether the repository can be read as-is (public), needs a credential, was given a
/// good or a bad one, or cannot be reached at all. The verdict comes from git itself (<c>ls-remote</c>), the only
/// answer that is true for every host; the provider's API only adds colour (description, stars, licence).
/// </summary>
public sealed class AccessProbeService
{
    /// <summary>How long the answer to "can this be read without a credential?" is taken as still true.</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(60);

    private readonly GitRunner _git;
    private readonly ProviderClient _provider;
    private readonly HostGate _gate;
    private readonly TracerOptions _options;
    private readonly ILogger<AccessProbeService> _log;

    public AccessProbeService(GitRunner git, ProviderClient provider, HostGate gate, IOptions<TracerOptions> options, ILogger<AccessProbeService> log)
    {
        _git = git;
        _provider = provider;
        _gate = gate;
        _options = options.Value;
        _log = log;
    }

    /// <summary>
    /// Asked without a credential, the answer is the same for every visitor. So it is asked once: a second click,
    /// a refresh, or ten people pasting the same link within a minute cost the host one <c>ls-remote</c> and one
    /// API call between them. A question that carries a credential is always asked on its own.
    /// </summary>
    public Task<AccessProbe> ProbeAsync(RepoRef repo, RepoCredential? credential, CancellationToken ct) =>
        credential is null && repo.NumericId is null && repo.CloneUrl.Length > 0
            ? _gate.OnceAsync("probe:" + repo.CloneUrl, Debounce, () => ProbeOnceAsync(repo, null, CancellationToken.None),
                keepIf: p => p.State is not (AccessState.Unreachable or AccessState.Blocked), ct)
            : ProbeOnceAsync(repo, credential, ct);

    private async Task<AccessProbe> ProbeOnceAsync(RepoRef repo, RepoCredential? credential, CancellationToken ct)
    {
        // A numeric GitHub id has to become owner/repo first.
        RepoRef? resolved = null;
        if (repo.NumericId is { } id && repo.Path.Length == 0)
        {
            var found = await _provider.ResolveGitHubIdAsync(id, credential, ct);
            if (found is null)
                return new AccessProbe
                {
                    State = credential is null ? AccessState.AuthRequired : AccessState.NotFound,
                    Message = credential is null
                        ? $"GitHub does not show a public repository with id {id}. If it is private, lend a token to look it up."
                        : $"GitHub has no repository with id {id} that this credential can see.",
                };
            repo = resolved = found;
        }

        var policy = await CheckHostAsync(repo, ct);
        if (policy is not null) return new AccessProbe { State = AccessState.Blocked, Message = policy, Resolved = resolved };

        if (_gate.Resting(repo.Host) is { } resting)
            return new AccessProbe { State = AccessState.Blocked, Message = SlowDownMessage(repo.Host, resting), Resolved = resolved };

        var auth = credential is null ? null : new GitAuth(repo.Host, credential, repo.Provider);
        var result = await _git.RunAsync(null, ["ls-remote", "--symref", "--", repo.CloneUrl], auth, TimeSpan.FromSeconds(45), ct, 8 * 1024 * 1024);

        if (result.Ok)
        {
            var (defaultBranch, headSha, branches, tags) = ParseLsRemote(result.StdOut);
            if (headSha is null && branches == 0)
                return new AccessProbe { State = AccessState.Empty, Message = "The repository exists but has no commits yet, so there is nothing to trace.", Resolved = resolved };

            var meta = await _provider.GetMetaAsync(repo, credential, ct);
            var isPublic = credential is null;
            return new AccessProbe
            {
                State = isPublic ? AccessState.Public : AccessState.Authorized,
                Message = isPublic
                    ? "Public repository: readable without a credential."
                    : "The credential works. It gives read access to this repository.",
                DefaultBranch = defaultBranch ?? meta?.DefaultBranch,
                HeadSha = headSha,
                Branches = branches,
                Tags = tags,
                Refs = RefsFingerprint(result.StdOut),
                Meta = meta,
                Resolved = resolved,
            };
        }

        var err = result.StdErr.ToLowerInvariant();
        _log.LogInformation("Probe of {Host}/{Path} failed with exit {Code}", repo.Host, repo.Path, result.ExitCode);

        if (result.TimedOut)
            return Fail(AccessState.Unreachable, $"{repo.Host} did not answer in time.");
        if (SaysSlowDown(err))
            return Fail(AccessState.Blocked, SlowDownMessage(repo.Host, _gate.SlowDown(repo.Host)));
        if (err.Contains("could not resolve host") || err.Contains("failed to connect") || err.Contains("connection refused") ||
            err.Contains("connection timed out") || err.Contains("couldn't connect") || err.Contains("ssl") && err.Contains("certificate"))
            return Fail(AccessState.Unreachable, $"Could not reach {repo.Host}. Check the address.");

        var wantsAuth = err.Contains("terminal prompts disabled") || err.Contains("authentication failed") ||
                        err.Contains("could not read username") || err.Contains("could not read password") ||
                        err.Contains("http basic: access denied") || err.Contains("returned error: 401") ||
                        err.Contains("returned error: 403") || err.Contains("invalid credentials") ||
                        err.Contains("logon failed") || err.Contains("access denied");
        var notFound = err.Contains("not found") || err.Contains("returned error: 404") || err.Contains("does not exist") ||
                       err.Contains("does not appear to be a git repository");

        if (credential is null)
        {
            if (wantsAuth)
                return Fail(AccessState.AuthRequired, repo.Provider switch
                {
                    RepoProvider.GitHub => "GitHub will not show this repository without a credential. It is private, or the name is misspelt (GitHub answers the same for both).",
                    _ => $"{repo.ProviderName} wants a credential for this repository. It is private, or it does not exist.",
                });
            if (notFound)
                return Fail(repo.Provider is RepoProvider.GitLab or RepoProvider.Bitbucket or RepoProvider.AzureDevOps
                        ? AccessState.AuthRequired : AccessState.NotFound,
                    repo.Provider is RepoProvider.GitLab or RepoProvider.Bitbucket or RepoProvider.AzureDevOps
                        ? $"{repo.ProviderName} does not show this repository publicly. It is private, or the address is wrong."
                        : "No repository was found at that address.");
        }
        else
        {
            if (notFound)
                return Fail(AccessState.NotFound, "The credential was accepted, but it cannot see this repository. Check the name, and that the token covers this repository.");
            if (wantsAuth)
                return Fail(AccessState.AuthFailed, RejectionMessage(repo, err));
        }
        return Fail(AccessState.Unreachable, "git could not read that repository: " + FirstLine(Redact(result.StdErr, credential)));

        AccessProbe Fail(AccessState state, string message) => new() { State = state, Message = message, Resolved = resolved };
    }

    /// <summary>
    /// Why a credential was turned away, from git's (lower-cased) error output. A host that does not know the
    /// credential answers 401, and git then tries to ask for another one. A host that knows it but will not let it
    /// read this repository answers 403. The two need different fixes, so they get different words.
    /// </summary>
    internal static string RejectionMessage(RepoRef repo, string err)
    {
        var known = err.Contains("returned error: 403") || err.Contains("not granted") || err.Contains("access denied");
        var gitHub = repo.Provider is RepoProvider.GitHub or RepoProvider.Gist;
        if (known)
            return gitHub
                ? "GitHub recognised the token, but the token may not read this repository. On a fine-grained token, add this repository under Repository access and set Contents to Read-only. On a classic token, tick the repo scope."
                : $"{repo.ProviderName} recognised the credential, but it has no read access to this repository's contents.";
        return gitHub
            ? "GitHub did not recognise that token. It was mistyped or cut short when pasted, or it has expired or been revoked. Copy the whole token again (it starts with github_pat_ or ghp_)."
            : $"{repo.ProviderName} did not recognise that credential. It may be mistyped, expired or revoked" +
              (repo.Provider is RepoProvider.Bitbucket or RepoProvider.Generic ? ", or it needs the user name that goes with it." : ".");
    }

    internal static (string? DefaultBranch, string? HeadSha, int Branches, int Tags) ParseLsRemote(string output)
    {
        string? branch = null, head = null;
        int branches = 0, tags = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length != 2) continue;
            if (parts[0].StartsWith("ref: refs/heads/", StringComparison.Ordinal) && parts[1] == "HEAD") branch = parts[0]["ref: refs/heads/".Length..];
            else if (parts[1] == "HEAD") head = parts[0];
            else if (parts[1].StartsWith("refs/heads/", StringComparison.Ordinal)) branches++;
            else if (parts[1].StartsWith("refs/tags/", StringComparison.Ordinal) && !parts[1].EndsWith("^{}", StringComparison.Ordinal)) tags++;
        }
        return (branch, head, branches, tags);
    }

    /// <summary>
    /// Every line git listed, in a fixed order, hashed. The same fingerprint means the same commits behind the
    /// same names: nothing was pushed, moved or deleted in between.
    /// </summary>
    internal static string RefsFingerprint(string lsRemote)
    {
        var lines = lsRemote.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))), 0, 16).ToLowerInvariant();
    }

    /// <summary>Whether git's (lower-cased) error output is the host asking for fewer requests.</summary>
    internal static bool SaysSlowDown(string err) =>
        err.Contains("returned error: 429") || err.Contains("http 429") || err.Contains("too many requests") || err.Contains("rate limit");

    internal static string SlowDownMessage(string host, DateTimeOffset until) =>
        $"{host} has asked this host to slow down, so it is being left alone for a while. Try again after {HostGate.Until(until)}.";

    /// <summary>Refuses addresses the host should not be made to call: loopback, private ranges, link-local, metadata endpoints.</summary>
    private async Task<string?> CheckHostAsync(RepoRef repo, CancellationToken ct)
    {
        if (repo.Provider == RepoProvider.Local)
            return _options.AllowLocalPaths ? null : "Local paths are not accepted.";
        if (!repo.CloneUrl.StartsWith("https://", StringComparison.Ordinal)) return "Only https repositories can be traced.";
        if (_options.AllowPrivateHosts) return null;

        var host = repo.Host.Split(':')[0];
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (SocketException)
        {
            return null; // let git report "could not resolve host" in its own words
        }
        return addresses.Any(IsInternal) ? "That address is on a private network, which this host is not allowed to reach." : null;
    }

    internal static bool IsInternal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6Any);
        var b = ip.GetAddressBytes();
        return b[0] switch
        {
            0 or 10 or 127 => true,
            100 when b[1] is >= 64 and <= 127 => true,   // carrier-grade NAT
            169 when b[1] == 254 => true,                // link-local and cloud metadata
            172 when b[1] is >= 16 and <= 31 => true,
            192 when b[1] == 168 => true,
            >= 224 => true,
            _ => false,
        };
    }

    internal static string Redact(string text, RepoCredential? credential)
    {
        if (credential is not null && credential.TryGetSecret(out var secret) && secret.Length > 0) text = text.Replace(secret, "***");
        return text;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "unknown error";
        return line.Length > 240 ? line[..240] + "…" : line;
    }
}
