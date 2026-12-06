using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>Where an intake ends: a trace of the history, which gives the ARK score, or a look at plan and usage.</summary>
public enum Purpose { Trace, Usage }

public static class Purposes
{
    /// <summary>The purpose a form names. Anything else is a trace, which is what the home page is for.</summary>
    public static Purpose Parse(string? value) =>
        string.Equals(value?.Trim(), "usage", StringComparison.OrdinalIgnoreCase) ? Purpose.Usage : Purpose.Trace;

    /// <summary>The word the form, the script and the access panel use for it.</summary>
    public static string Key(this Purpose purpose) => purpose == Purpose.Usage ? "usage" : "trace";
}

/// <summary>What the one form posts, whichever way it is headed.</summary>
public sealed class StartRequest
{
    public string? Input { get; set; }
    public string? Username { get; set; }
    public string? Token { get; set; }
    public string? Grant { get; set; }
    /// <summary>trace | usage</summary>
    public string? Purpose { get; set; }
}

/// <summary>
/// What the common steps settled before the road forks: which repository was meant, where the visitor is headed,
/// and the one credential that came with the request, if any.
/// </summary>
public sealed class Intake
{
    private readonly Action? _spend;

    internal Intake(Purpose purpose, RepoRef repo, RepoCredential? credential, string mode, Action? spend)
    {
        Purpose = purpose;
        Repo = repo;
        Credential = credential;
        Mode = mode;
        _spend = spend;
    }

    public Purpose Purpose { get; }
    public RepoRef Repo { get; }
    public RepoCredential? Credential { get; }

    /// <summary>
    /// How the credential came: none | token | device | embedded. "device" is an approval given on GitHub, whether
    /// by a typed code or by the redirect: the word is the one the host's record has always used for it.
    /// </summary>
    public string Mode { get; }

    /// <summary>
    /// One approval on GitHub pays for one trace or one look. A destination calls this at the moment it uses the
    /// approval, and the host forgets it. Any other credential has nothing to spend.
    /// </summary>
    public void Spend() => _spend?.Invoke();
}

/// <summary>
/// The steps a trace and a look at plan and usage share: read what was pasted, see where the visitor is headed, and
/// pick the credential. Access itself is settled after the fork, because the two ask for different things: a trace
/// needs to read the repository, a look needs the owner's plan and bill.
/// </summary>
public sealed class RepoIntake(RepoReferenceParser parser, GitHubGrants grants)
{
    public const int MaxToken = 4096, MaxUsername = 256;

    /// <summary>How the pasted text reads. Offline: no host is asked anything.</summary>
    public ParseOutcome Read(string? input) => parser.Parse(input);

    /// <summary>
    /// A repository as text this intake reads back to the same repository, with nothing else in it: what a visitor
    /// pasted may carry a credential, and this is what is kept while they are away approving on GitHub.
    /// </summary>
    public static string Reference(RepoRef repo) =>
        (repo.NumericId is { } id && repo.Path.Length == 0 ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : repo.Path) +
        (repo.Branch is { Length: > 0 } branch ? "@" + branch : "");

    /// <summary>
    /// Opens an intake, or says why the input cannot be read. Of the credentials a request can carry, one is used:
    /// a token typed into the form, then a one-time approval on GitHub, then one embedded in the pasted link.
    /// </summary>
    public Intake? Open(StartRequest request, out string? error)
    {
        var parsed = parser.Parse(request.Input);
        error = parsed.Error;
        if (!parsed.Ok) return null;
        var repo = parsed.Repo!;
        var purpose = Purposes.Parse(request.Purpose);

        if (!string.IsNullOrWhiteSpace(request.Token) && request.Token.Length <= MaxToken)
        {
            var username = request.Username is { Length: <= MaxUsername } ? request.Username : null;
            return new Intake(purpose, repo, new RepoCredential(username, request.Token.Trim()), "token", null);
        }

        // An approval given on GitHub is a GitHub token: it is never offered to another host.
        if (repo.Provider == RepoProvider.GitHub && grants.Peek(request.Grant) is { } granted)
            return new Intake(purpose, repo, granted, "device", () => grants.Take(request.Grant));

        return parsed.EmbeddedCredential is { } embedded
            ? new Intake(purpose, repo, embedded, "embedded", null)
            : new Intake(purpose, repo, null, "none", null);
    }
}
