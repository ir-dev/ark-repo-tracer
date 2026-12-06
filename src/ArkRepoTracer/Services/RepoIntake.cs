using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>
/// Where an intake ends. A trace reads everything at once: the whole history, which gives the ARK score, and, for a
/// GitHub repository, the owner's plan and usage beside it. A look reads plan and usage alone: it is how a report page
/// reads them again, with access lent, without tracing the history a second time.
/// </summary>
public enum Purpose { Trace, Usage }

public static class Purposes
{
    /// <summary>The purpose a form names. Anything else is a trace, which is what the one form is for.</summary>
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
    /// <summary>For a look: the report page it was asked from, to go back to with plan and usage filled in.</summary>
    public string? Back { get; set; }
    /// <summary>
    /// <c>none</c> when the visitor, asked which report they want, chose the one that needs no access. Nothing lent
    /// is used then, whatever else the request carries. Anything else leaves the choice open.
    /// </summary>
    public string? Access { get; set; }

    /// <summary>The word <see cref="Access"/> carries for the report that needs no access.</summary>
    public const string NoAccess = "none";

    /// <summary>Whether the visitor chose to go on with nothing lent.</summary>
    public bool ChoseNoAccess => string.Equals(Access?.Trim(), NoAccess, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// What the common steps settled before the road forks: which repository was meant, where the visitor is headed,
/// and the one credential that came with the request, if any.
/// </summary>
public sealed class Intake
{
    private readonly Func<bool>? _spend;

    internal Intake(Purpose purpose, RepoRef repo, RepoCredential? credential, string mode, Func<bool>? spend, bool withoutAccess = false)
    {
        Purpose = purpose;
        Repo = repo;
        Credential = credential;
        Mode = mode;
        _spend = spend;
        WithoutAccess = withoutAccess;
    }

    public Purpose Purpose { get; }
    public RepoRef Repo { get; }
    public RepoCredential? Credential { get; }

    /// <summary>
    /// The visitor was asked which report they want and chose the one without access: the trace goes ahead with what
    /// anyone may read, and is not stopped to ask again (see <see cref="AccessPlan.AsksFirst"/>).
    /// </summary>
    public bool WithoutAccess { get; }

    /// <summary>
    /// How the credential came: none | token | device | embedded. "device" is an approval given on GitHub, whether
    /// by a typed code or by the redirect: the word is the one the host's record has always used for it.
    /// </summary>
    public string Mode { get; }

    /// <summary>
    /// One approval on GitHub pays for one trace (with its look at plan and usage) or one look on its own. The road
    /// calls this as soon as it holds the credential, and the host forgets the approval: from then on the road owns
    /// the credential and wipes it when it is done. Any other credential has nothing to spend.
    /// <para>False when another request spent the same approval first. That request owns the credential: this one
    /// must not use it, nor wipe it.</para>
    /// </summary>
    public bool Spend() => _spend is null || _spend();
}

/// <summary>
/// How the one access lent for a trace is split between git and GitHub's API. Git is given it only for a repository
/// that needs it: a public repository is cloned with nothing. The look at plan and usage reads with it on
/// api.github.com, for a GitHub.com repository only, public or private: the owner's plan, bill and packages are what
/// a public repository's visitor lends it for. A token for another host never reaches GitHub's API.
/// </summary>
/// <param name="Git">What git clones with: the lent credential for a repository that needed it, otherwise none.</param>
/// <param name="Api">What the look reads with: the lent credential for a GitHub.com repository, otherwise none.</param>
/// <param name="Look">Whether a look is taken at all: for GitHub.com repositories, with access or without.</param>
public sealed record AccessPlan(RepoCredential? Git, RepoCredential? Api, bool Look)
{
    public static AccessPlan For(bool isPublic, RepoCredential? lent, bool gitHubLook) =>
        new(isPublic ? null : lent, gitHubLook ? lent : null, gitHubLook);

    /// <summary>
    /// Whether a trace stops, once access is checked and before anything is traced, to ask which report the visitor
    /// wants. Only where there are two: a public GitHub.com repository, which can be traced in full with nothing lent,
    /// or with access lent once, which adds the owner's plan, usage and packages. Not when access came with the
    /// request (a token, an approval, a link that carries one), nor once the visitor chose to lend nothing. A private
    /// repository has one way in, access; a public repository elsewhere has nothing more to show for a token.
    /// </summary>
    public static bool AsksFirst(bool isPublic, RepoCredential? lent, bool gitHubLook, bool withoutAccess) =>
        isPublic && gitHubLook && lent is null && !withoutAccess;
}

/// <summary>
/// The steps a trace and a look at plan and usage share: read what was pasted, see where the visitor is headed, and
/// pick the credential. One credential serves everything a trace reads: the repository (when it is private), its
/// Actions data, the owner's plan and bill, and the owner's packages (see <see cref="GitHubAccess"/>).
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
    /// a token typed into the form, then a one-time approval on GitHub, then one embedded in the pasted link. A
    /// visitor who chose the report without access gets none of them: an approval is then left unspent.
    /// </summary>
    public Intake? Open(StartRequest request, out string? error)
    {
        var parsed = parser.Parse(request.Input);
        error = parsed.Error;
        if (!parsed.Ok) return null;
        var repo = parsed.Repo!;
        var purpose = Purposes.Parse(request.Purpose);

        if (request.ChoseNoAccess) return new Intake(purpose, repo, null, "none", null, withoutAccess: true);

        if (!string.IsNullOrWhiteSpace(request.Token) && request.Token.Length <= MaxToken)
        {
            var username = request.Username is { Length: <= MaxUsername } ? request.Username : null;
            return new Intake(purpose, repo, new RepoCredential(username, request.Token.Trim()), "token", null);
        }

        // An approval given on GitHub is a GitHub token: it is never offered to another host.
        if (repo.Provider == RepoProvider.GitHub && grants.Peek(request.Grant) is { } granted)
            return new Intake(purpose, repo, granted, "device", () => ReferenceEquals(grants.Take(request.Grant), granted));

        return parsed.EmbeddedCredential is { } embedded
            ? new Intake(purpose, repo, embedded, "embedded", null)
            : new Intake(purpose, repo, null, "none", null);
    }
}
