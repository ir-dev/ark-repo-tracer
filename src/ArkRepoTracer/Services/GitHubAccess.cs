namespace ArkRepoTracer.Services;

/// <summary>
/// One GitHub access for everything a trace reads: the repository itself when it is private, its Actions data, the
/// owner's plan and this month's bill, and the owner's packages. The visitor lends it once, as a one-time approval on
/// GitHub or as a token, and the same credential serves the access check, the clone, the CI runs and the look at plan
/// and usage. It is held in memory for that one trace and wiped.
/// <para>
/// Each way of lending reads a little differently, because GitHub's credentials do. The approval asks for classic
/// scopes, which come no smaller, and reads everything. A fine-grained token can be held to reading, but GitHub does
/// not let one read packages. A classic token reads everything, like the approval. The access panel offers all three
/// and says what each one shows.
/// </para>
/// </summary>
public static class GitHubAccess
{
    /// <summary>
    /// What the approval on GitHub asks for, whether by a typed code or by the redirect: reading a private repository
    /// and its Actions data (<c>repo</c>, the narrowest classic scope that reads one), a personal account's plan and
    /// bill (<c>user</c>: GitHub names no narrower scope for the bill), an organization's plan (<c>read:org</c>), and
    /// the owner's packages (<c>read:packages</c>). Nothing here can write, except what <c>repo</c> and <c>user</c>
    /// carry by GitHub's own design; this host only ever reads.
    /// </summary>
    public const string Scopes = "repo user read:org read:packages";

    /// <summary>The same scopes, as GitHub's form for a classic token takes them.</summary>
    public static readonly IReadOnlyList<string> ClassicScopes = ["repo", "read:org", "user", "read:packages"];

    // What to grant, in the words of GitHub's own token pages.
    public const string NeedsContents = "Repository permissions → Contents: Read-only";
    public const string NeedsPackages = "read:packages (a classic token, or the approval on GitHub: GitHub does not let a fine-grained token read packages)";

    /// <summary>
    /// GitHub's form for a fine-grained token, with every grant one trace reads already filled in: the repository's
    /// contents (for a private one), its Actions data, and the owner's plan (and, for an organization, its bill).
    /// GitHub cannot pick the repository through the link, so "Only select repositories" stays for the visitor.
    /// </summary>
    /// <remarks>
    /// The parameters are GitHub's own:
    /// https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens#pre-filling-fine-grained-personal-access-token-details-using-url-parameters
    /// A personal account's link names no resource owner: GitHub then takes the visitor's own account, the only owner
    /// under which it lists Plan. The name carries the minute, because GitHub refuses a name a token already has, and
    /// a visitor who was refused comes back for a second token.
    /// </remarks>
    public static string FineGrainedUrl(bool organization, string? owner, DateTimeOffset now)
    {
        var query = new List<string>
        {
            "name=" + Uri.EscapeDataString($"ARK Repo Tracer {now.UtcDateTime:yyyy-MM-dd HH:mm}"),
            "description=" + Uri.EscapeDataString("Read-only, for one trace in ARK Repo Tracer: the repository, its Actions data, and the plan and usage. Revoke it when you are done."),
            "expires_in=7",
            "contents=read",
            "actions=read",
        };
        if (organization)
        {
            if (owner is { Length: > 0 }) query.Add("target_name=" + Uri.EscapeDataString(owner));
            query.Add("organization_plan=read");
            query.Add("organization_administration=read");
        }
        else query.Add("plan=read");
        return "https://github.com/settings/personal-access-tokens/new?" + string.Join('&', query);
    }

    /// <summary>
    /// GitHub's form for a classic token, with the same scopes as the approval ticked. The one way of lending a token
    /// that also reads packages. GitHub's form takes the scopes and a note; the expiry is picked on the form.
    /// </summary>
    public static string ClassicUrl(DateTimeOffset now) =>
        "https://github.com/settings/tokens/new?scopes=" + string.Join(',', ClassicScopes) +
        "&description=" + Uri.EscapeDataString($"ARK Repo Tracer {now.UtcDateTime:yyyy-MM-dd HH:mm} (read only; revoke when done)");

    /// <summary>What each grant lets the report show, for the access panel. <c>For</c> is user, org, or null for both.</summary>
    public static IReadOnlyList<(string Grant, string Shows, string? For)> Grants { get; } =
    [
        ("Contents: Read-only", "the repository itself, when it is private: its whole history, for the ARK score", null),
        ("Actions: Read-only", "the Actions cache, artifacts and workflow runs of a private repository", null),
        ("Plan: Read-only", "a personal account's plan, and this month's usage and bill", "user"),
        ("Plan: Read-only", "an organization's plan and seats", "org"),
        ("Administration: Read-only", "an organization's usage and bill this month", "org"),
        ("read:packages", "the owner's packages: which take up the storage, their versions, and what can go", null),
    ];

    /// <summary>The links the access panel's script fills in for one owner, so the grants are written in one place.</summary>
    public static object Links(string? owner, DateTimeOffset now) => new
    {
        user = FineGrainedUrl(false, owner, now),
        org = FineGrainedUrl(true, owner, now),
        classic = ClassicUrl(now),
    };
}
