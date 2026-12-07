using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>How one question to GitHub went.</summary>
public enum AskState
{
    Got,          // answered
    Locked,       // not asked: it needs access the visitor has not lent
    Refused,      // asked with the visitor's access, and GitHub said no
    NotOffered,   // GitHub does not give this for this account, or not to this token's owner
    Skipped,      // not asked, or not answered: GitHub was busy or asked this host to wait
}

/// <summary>One question put to GitHub for the page, and its answer.</summary>
/// <param name="Needs">What to grant for it, in the words of GitHub's token page.</param>
public sealed record Ask(string Key, string What, AskState State, string? Needs = null, string? Note = null);

public sealed record RepoFacts(string FullName, bool Private, string Visibility, bool Archived, bool Fork, long SizeKb,
    string Owner, bool OwnerIsOrg, string? DefaultBranch);

public sealed record PlanFacts(string RawName, GitHubPlans.Plan? Plan, int? Seats, int? FilledSeats, int? PrivateRepos, long? DiskUsageKb);

/// <summary>One line of the month's bill: a product and SKU, for the whole account and for this repository.</summary>
public sealed record BillLine(string Product, string Sku, string Unit, double Quantity, decimal Gross, decimal Discount, decimal Net,
    double RepoQuantity, decimal RepoGross, decimal RepoNet);

/// <summary>
/// One repository's part of one meter this month, from the bill's lines, which name a repository for each SKU.
/// </summary>
/// <param name="Repository">As GitHub wrote it (<c>owner/repo</c> or the bare name); null for usage tied to no repository.</param>
/// <param name="Meter">actions-storage · packages-storage · cache-storage · actions-compute · lfs-storage · lfs-bandwidth · packages-transfer</param>
/// <param name="Quantity">GB-hours for storage (a GB-month line turned into hours), minutes for compute, GB for data moved.</param>
public sealed record RepoUsage(string? Repository, string Meter, double Quantity, decimal Gross, decimal Net);

/// <summary>One day's storage on the shared meter, in GB-hours. A day held for 24 hours: divided by 24, it is the GB held that day.</summary>
public sealed record DayStorage(DateOnly Day, double ActionsGbHours, double PackagesGbHours);

/// <summary>One repository's storage on the shared meter on one day, in GB-hours (over 24: the GB it held that day).</summary>
/// <param name="Repository">As GitHub wrote it; null for packages linked to no repository.</param>
public sealed record RepoDayStorage(string? Repository, DateOnly Day, double ActionsGbHours, double PackagesGbHours);

public sealed record BillingFacts(int Year, int Month, IReadOnlyList<BillLine> Lines)
{
    /// <summary>Each repository's part of each meter, largest first.</summary>
    public IReadOnlyList<RepoUsage> ByRepository { get; init; } = [];
    /// <summary>The shared storage meter day by day, oldest first.</summary>
    public IReadOnlyList<DayStorage> StorageDays { get; init; } = [];
    /// <summary>The shared storage meter day by day and repository, oldest first: what each repository held, and whether it grew.</summary>
    public IReadOnlyList<RepoDayStorage> RepoDays { get; init; } = [];
}

/// <summary>A repository's own setting for how long new artifacts and logs are kept, as GitHub answered it.</summary>
/// <param name="Days">Days a new artifact is kept when its upload step sets no retention-days of its own.</param>
/// <param name="MaximumDays">The most the repository may set: its organization's limit, or GitHub's own (90 days for a
/// public repository, 400 for a private one). Zero when GitHub did not say.</param>
public sealed record RetentionFacts(int Days, int MaximumDays);

/// <summary>
/// Another repository of the account, one the bill names among the largest holders of Actions artifact storage this
/// month, read for a closer look: its live artifacts and its retention setting. Read only with access that reads the
/// bill, and only for the owner's own repositories, each name checked before it goes into a path.
/// </summary>
/// <param name="FullName">owner/repo.</param>
/// <param name="ActionsGbHours">Its artifact storage on this month's bill, in GB-hours.</param>
/// <param name="Note">What of it was not read, and why; null when both were.</param>
public sealed record AccountRepo(string FullName, double ActionsGbHours, ArtifactFacts? Artifacts, RetentionFacts? Retention, string? Note = null);

/// <param name="LimitRead">The limit came from the repository's own setting; otherwise it is GitHub's default.</param>
public sealed record CacheFacts(long Bytes, int Count, double LimitGb, bool LimitRead);

/// <summary>Artifacts that share a name once the digits in it are set aside (<c>build-1234</c> and <c>build-1240</c> are <c>build-#</c>).</summary>
/// <param name="NewestUpload">The newest upload of the pattern among those read, live or expired.</param>
/// <param name="LastExpiry">When its last live artifact expires on its own: what it holds stays until then, unless deleted.</param>
/// <param name="ByteDaysLeft">Each live artifact's bytes times the days it has left before it expires, summed: the
/// storage that deleting it now spares, before it would go on its own.</param>
public sealed record ArtifactGroup(string Pattern, int Live, long LiveBytes, int Expired, DateTimeOffset? NewestUpload, DateTimeOffset? NextExpiry,
    DateTimeOffset? LastExpiry = null, double ByteDaysLeft = 0);

/// <param name="Read">How many of <paramref name="Total"/> were read (the first pages only).</param>
public sealed record ArtifactFacts(int Total, int Read, int Live, long LiveBytes, int Expired)
{
    /// <summary>The artifacts read, by name pattern, most live bytes first.</summary>
    public IReadOnlyList<ArtifactGroup> Groups { get; init; } = [];
    /// <summary>Days from upload to expiry, the median of the newest live artifacts: the retention in force.</summary>
    public double? RetentionDays { get; init; }
    /// <summary>Bytes uploaded in the last <see cref="PlanUsageService.RecentDays"/> days, among those read.</summary>
    public long RecentBytes { get; init; }
    public int RecentCount { get; init; }
    /// <summary>Every artifact read was that recent, so the window may hold more than was read.</summary>
    public bool RecentCut { get; init; }
    /// <summary>Live Docker build records (<c>*.dockerbuild</c>), uploaded by the build action on its own.</summary>
    public int BuildRecords { get; init; }
    public int BuildRecordsOlderThan3Days { get; init; }
    public int BuildRecordsKept90Days { get; init; }
    /// <summary>Workflow runs among those read, and those that stored near-identical artifacts more than once.</summary>
    public int RunsRead { get; init; }
    public int RunsWithDuplicates { get; init; }
    /// <summary>Live bytes that expire on their own within 7 days, and within 30 (the 7 included), among those read.</summary>
    public long ExpiringWithin7Days { get; init; }
    public long ExpiringWithin30Days { get; init; }
    /// <summary>When the last live artifact read expires on its own.</summary>
    public DateTimeOffset? LastExpiry { get; init; }
}

/// <summary>What the active versions of one package showed. GitHub gives no size for a version, so none is kept.</summary>
/// <param name="Read">Versions read: the newest hundred at most.</param>
/// <param name="Untagged">Container versions whose tag list is empty. Some are children of a multi-platform image, which deleting would break.</param>
/// <param name="PreReleases">Versions with a suffix after the numbers (1.2.3-ci.4, 1.0-SNAPSHOT). Not counted for containers.</param>
/// <param name="Last30Days">Versions published in the last 30 days.</param>
public sealed record PackageVersionFacts(int Read, int Untagged, int OlderThan90Days, int PreReleases, int Last30Days,
    DateTimeOffset? Newest, DateTimeOffset? Oldest, bool Truncated);

/// <summary>One package of the owner, as GitHub lists it. GitHub's API gives no package or version size.</summary>
/// <param name="Type">npm · maven · rubygems · docker · nuget · container</param>
/// <param name="Repository">The repository it is linked to (<c>owner/repo</c>), or null when it is linked to none.</param>
/// <param name="RepositoryPublic">Whether that repository is public; null when GitHub did not say.</param>
public sealed record PackageFacts(string Type, string Name, string Visibility, int VersionCount, string? Repository, bool? RepositoryPublic,
    bool? RepositoryArchived, DateTimeOffset? Created, DateTimeOffset? Updated, string? HtmlUrl, PackageVersionFacts? Versions = null)
{
    /// <summary>Not public: private, or internal to an organization. Both are billed.</summary>
    public bool Private => !Visibility.Equals("public", StringComparison.OrdinalIgnoreCase);

    /// <summary>The registries whose private storage GitHub bills. Container images (ghcr.io) are free today.</summary>
    public static readonly IReadOnlySet<string> MeteredTypes = new HashSet<string> { "npm", "maven", "nuget", "rubygems" };

    /// <summary>Private, in a registry whose storage GitHub bills.</summary>
    public bool Metered => Private && MeteredTypes.Contains(Type);

    public bool IsContainer => Type is "container" or "docker";
}

/// <param name="Packages">Billed first (private, in a registry GitHub bills), then private, then most versions first.</param>
/// <param name="TypesFull">Types whose list filled a whole page: there may be more than were read.</param>
public sealed record PackagesFacts(IReadOnlyList<PackageFacts> Packages, IReadOnlyList<string> TypesRead, IReadOnlyList<string> TypesFull, IReadOnlyList<string> TypesNotRead)
{
    public bool AllTypesRead => TypesNotRead.Count == 0;
    /// <summary>Whether every registry GitHub bills was listed, so "no private billed package" can be said.</summary>
    public bool MeteredTypesRead => PackageFacts.MeteredTypes.All(TypesRead.Contains);
}

public sealed record RunDay(int Day, int Runs, double Minutes);

/// <param name="WallMinutes">Run time from start to finish, summed. Not billed minutes: billing counts each job, rounded up, at its runner's price.</param>
public sealed record RunFacts(int Total, int Read, int Succeeded, int Failed, int Cancelled, int Other, double WallMinutes, IReadOnlyList<RunDay> Days);

/// <summary>
/// One look at a repository's plan and usage: what GitHub answered, at one moment. It holds no credential, only
/// answers. It lives in this host's memory for a few minutes, for the browser that asked, and is never written down.
/// </summary>
public sealed class UsageSnapshot
{
    public required string Id { get; init; }
    public required string OwnerKey { get; init; }
    public required RepoRef Repo { get; init; }
    public required DateTimeOffset At { get; init; }
    /// <summary>none | token | device</summary>
    public required string Access { get; init; }
    public required RepoFacts Facts { get; init; }
    public required IReadOnlyList<Ask> Asks { get; init; }
    /// <summary>Requests made to GitHub for this look, and when the last one was answered.</summary>
    public int Calls { get; init; }
    public DateTimeOffset LastCall { get; init; }

    public string? TokenLogin { get; init; }
    public PlanFacts? Plan { get; init; }
    public BillingFacts? Billing { get; init; }
    public CacheFacts? Cache { get; init; }
    public ArtifactFacts? Artifacts { get; init; }
    /// <summary>This repository's own artifact and log retention setting, when the access lent could read it.</summary>
    public RetentionFacts? Retention { get; init; }
    public RunFacts? Runs { get; init; }
    /// <summary>The owner's packages, when the access lent can read them.</summary>
    public PackagesFacts? Packages { get; init; }
    /// <summary>
    /// The account's other repositories that the bill names among the largest holders of artifact storage, read for a
    /// closer look. Empty without the bill: only access that reads the account's bill reads them.
    /// </summary>
    public IReadOnlyList<AccountRepo> AccountRepos { get; init; } = [];

    /// <summary>The lent token's own rate-limit window, as of the last call. Never this host's.</summary>
    public RateWindow? Rate { get; init; }
    /// <summary>The scopes of a classic token or a one-time approval, as GitHub listed them.</summary>
    public string? Scopes { get; init; }
    /// <summary>What kind of credential was lent, told from its prefix (never the credential): classic · oauth · fine-grained · app · other. Null without one.</summary>
    public string? TokenKind { get; init; }
    public string? TokenExpires { get; init; }

    public bool Lent => Access != "none";
}

/// <param name="Status">ready (with a snapshot) · auth (access is needed, or the access lent was refused) · blocked</param>
/// <param name="OwnerIsOrg">For "auth": whether the owner is an organization, so the access asked for fits; null when not known.</param>
public sealed record UsageOutcome(string Status, string Message, UsageSnapshot? Snapshot = null, bool? OwnerIsOrg = null, string? Owner = null, bool TokenRefused = false);

/// <summary>
/// Asks GitHub what a repository's owner is on (the plan) and how much of it is used this month, what the repository
/// itself takes up and how long it keeps artifacts, and, with access that can read them, the owner's packages. With
/// access that reads the account's bill, the account's other repositories that hold the most artifact storage are read
/// too, so what to clear can be named wherever in the account it is. About eight API calls a look, up to twenty-seven
/// with all of it, through the same polite gate as everything else (one at a time, a second apart, none while GitHub
/// asks for room), so a look takes ten to thirty seconds. Every question is written down with its answer, so the page
/// can say what it saw, what it was refused, and what to grant.
/// </summary>
public sealed partial class PlanUsageService
{
    /// <summary>How long a visitor's look stands in line for GitHub, per call. Traces in the background share the line.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Artifacts are listed a hundred at a time; this many pages at most.</summary>
    public const int ArtifactPages = 2;

    /// <summary>
    /// The registries GitHub lists packages for. The list takes one type per call (package_type is required), so a look
    /// asks once for each.
    /// </summary>
    public static readonly IReadOnlyList<string> PackageTypes = ["npm", "maven", "rubygems", "docker", "nuget", "container"];

    /// <summary>The packages whose versions are read: the first few, billed first, then private, most versions first. One call each.</summary>
    public const int PackageVersionReads = 5;

    /// <summary>Artifacts uploaded within this many days count as the repository's routine uploads.</summary>
    public const int RecentDays = 14;

    /// <summary>
    /// The account's other repositories read for a closer look, at most: those the bill names with the most artifact
    /// storage, each holding at least <see cref="AccountRepoFrom"/> of it. Two calls each (the artifacts, the retention
    /// setting). Only with access that reads the bill.
    /// </summary>
    public const int AccountRepoReads = 3;

    /// <summary>A repository holding less than this share of the account's artifact storage is not worth a closer look.</summary>
    public const double AccountRepoFrom = 0.05;

    /// <summary>
    /// The most calls one look can need: the repository id looked up (1), the repository (1), the plan (1), the bill (1),
    /// the cache and its limit (2), the artifacts (<see cref="ArtifactPages"/>), the retention setting (1), the runs (1),
    /// one package list per registry (6), the versions of <see cref="PackageVersionReads"/> packages, and two calls for each
    /// of <see cref="AccountRepoReads"/> repositories of the account. Twenty-seven, inside <see cref="MaxCalls"/>.
    /// </summary>
    public static readonly int WorstCaseCalls = 1 + 1 + 1 + 1 + 2 + ArtifactPages + 1 + 1 + PackageTypes.Count + PackageVersionReads + 2 * AccountRepoReads;

    /// <summary>
    /// The most calls one look makes. It holds api.github.com's one-call-a-second line while it runs, so other
    /// visitors' traces and looks wait behind it: past this, the rest is shown as not asked. Raised from 24 to 30 for
    /// the account's other repositories, which only access that reads the bill asks for, and which stop early once
    /// a repository holds little of the storage.
    /// </summary>
    public const int MaxCalls = 30;

    /// <summary>
    /// The part of this host's own allowance a look without access never spends: it is kept for what a trace cannot
    /// do without (the access check and the CI runs). Below it, a look asks nothing and says to try again later.
    /// </summary>
    public const int Reserve = 10;

    private readonly ProviderClient _api;
    private readonly HostGate _gate;
    private readonly ILogger<PlanUsageService> _log;

    public PlanUsageService(ProviderClient api, HostGate gate, ILogger<PlanUsageService> log)
    {
        _api = api;
        _gate = gate;
        _log = log;
    }

    public static bool Supports(RepoRef repo) =>
        repo.Provider == RepoProvider.GitHub && repo.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        (repo.NumericId is not null || repo.Path.Count(c => c == '/') == 1);

    // What to grant, in the words GitHub's fine-grained token page uses. "Plan" is offered twice: under Account
    // permissions, listed only while the token's resource owner is the visitor's own account, and under Organization
    // permissions, listed only while it is an organization.
    public const string NeedsActions = "Repository permissions → Actions: Read-only";
    public const string NeedsPlan = "Account permissions → Plan: Read-only";
    public const string NeedsOrgPlan = "Organization permissions → Plan: Read-only";
    public const string NeedsOrgAdmin = "Organization permissions → Administration: Read-only";
    // GitHub's reference names the repo scope for the retention setting, and no fine-grained permission.
    public const string NeedsRetention = "repo (a classic token, or the approval on GitHub)";

    /// <param name="access">How the credential came: none, token or device. Recorded on the snapshot.</param>
    /// <param name="ownerKey">The key the browser that asked holds for this look. A trace chooses it when it is queued,
    /// because the look is taken later, by the trace itself; otherwise a new one is made.</param>
    public async Task<UsageOutcome> LookAsync(RepoRef repo, RepoCredential? credential, string access, CancellationToken ct, string? ownerKey = null)
    {
        if (!Supports(repo))
            return new UsageOutcome("blocked", "Plan and usage reads GitHub.com repositories for now. GitLab, Bitbucket and Azure DevOps are on the way.");

        var asks = new List<Ask>();
        var calls = 0;
        RateWindow? rate = null;
        string? scopes = null, expires = null;
        var tokenKind = KindOf(credential);

        // Once GitHub has said this caller asks too often, the look asks nothing more: the rest is shown as not asked.
        var stopped = false;
        async Task<ApiAnswer> Call(string pathAndQuery)
        {
            if (stopped || calls >= MaxCalls) return new ApiAnswer(ApiAnswer.NotAsked, null);
            if (credential is null && _gate.OwnRemaining("api.github.com") is < Reserve) return new ApiAnswer(ApiAnswer.NotAsked, null);
            var answer = await _api.GitHubAsync(pathAndQuery, credential, ct, Patience);
            if (answer.Status != ApiAnswer.NotAsked) calls++;
            if (IsRateLimit(answer)) stopped = true;
            // What GitHub says about the token is kept only for a visitor's token, never for this host's own.
            if (credential is not null)
            {
                rate = answer.Rate ?? rate;
                scopes = answer.OAuthScopes ?? scopes;
                expires = answer.TokenExpires ?? expires;
            }
            return answer;
        }

        // A GitHub repository id becomes owner/repo first.
        if (repo.NumericId is { } id && repo.Path.Length == 0)
        {
            calls++;
            if (await _api.ResolveGitHubIdAsync(id, credential, ct) is not { } found)
                return credential is null
                    ? new UsageOutcome("auth", $"GitHub does not show a public repository with id {id}. If it is private, lend access to look it up.")
                    : new UsageOutcome("auth", $"GitHub has no repository with id {id} that this token can see.", TokenRefused: true);
            repo = found;
        }

        var owner = repo.Path.Split('/')[0];

        // ---- 1. The repository: is it there, whose is it, how big is it ----
        RepoFacts? seen = null;
        using (var answer = await Call($"/repos/{repo.Path}"))
        {
            if (answer.Ok) seen = ReadRepo(answer.Doc!.RootElement, repo.Path);
            else if (answer.Status == ApiAnswer.NotAsked) return Busy();
            else if (credential is not null)
                return answer.Status == 401
                    ? new UsageOutcome("auth", "GitHub did not accept that token. It may have expired or been revoked.", Owner: owner, TokenRefused: true)
                    : new UsageOutcome("auth", "GitHub accepted the token, but it cannot see this repository. Check the name, and that the token's repository access includes it." +
                                               (answer.AcceptedPermissions is { } p ? $" GitHub says it needs: {Permissions(p)}." : ""), Owner: owner, TokenRefused: true);
        }
        // Private or misspelt: GitHub answers the same for both. Without the visitor's access the call may have gone
        // out with this host's own metadata token, and a private repository seen that way is answered exactly as one
        // GitHub would not show: the same next call, the owner as it was pasted, nothing of what the token saw. Whether
        // that owner is a person or an organization is public, and decides which access to ask for.
        if (seen is null || credential is null && seen.Private)
        {
            using var who = await Call($"/users/{owner}");
            if (who.Status == 404) return new UsageOutcome("blocked", $"GitHub has no account called {owner}. Check the address.");
            bool? isOrg = who.Ok ? Str(who.Doc!.RootElement, "type") == "Organization" : null;
            return new UsageOutcome("auth", PrivateMessage, OwnerIsOrg: isOrg, Owner: owner);
        }
        var facts = seen;
        asks.Add(new Ask("repo", "Repository facts", AskState.Got));

        owner = facts.Owner;
        var isOrgOwner = facts.OwnerIsOrg;
        // A person's plan and bill come with one grant; an organization's plan and bill with one grant each.
        var planNeeds = isOrgOwner ? NeedsOrgPlan : NeedsPlan;
        var billNeeds = isOrgOwner ? NeedsOrgAdmin : NeedsPlan;

        // ---- 2. The plan ----
        PlanFacts? plan = null;
        string? login = null;
        if (credential is null)
            asks.Add(new Ask("plan", "The plan", AskState.Locked, planNeeds));
        else if (isOrgOwner)
        {
            using var org = await Call($"/orgs/{owner}");
            if (org.Ok && ReadPlan(org.Doc!.RootElement, organization: true) is { } p)
            {
                plan = p;
                asks.Add(new Ask("plan", "The plan", AskState.Got));
            }
            else if (org.Ok)
                asks.Add(new Ask("plan", "The plan", AskState.Refused, NeedsOrgPlan,
                    $"GitHub named {owner} but not its plan. It shows an organization's plan only to its owners, and only to a token with this permission."));
            else
                asks.Add(Refusal("plan", "The plan", org, planNeeds));
        }
        else
        {
            using var me = await Call("/user");
            if (me.Ok)
            {
                login = Str(me.Doc!.RootElement, "login");
                if (!string.Equals(login, owner, StringComparison.OrdinalIgnoreCase))
                    asks.Add(new Ask("plan", "The plan", AskState.NotOffered, Note: $"The token belongs to @{login}, and the repository to @{owner}. GitHub shows a plan only to the account itself."));
                else if (ReadPlan(me.Doc.RootElement, organization: false) is { } p)
                {
                    plan = p;
                    asks.Add(new Ask("plan", "The plan", AskState.Got));
                }
                else
                    asks.Add(new Ask("plan", "The plan", AskState.Refused, NeedsPlan,
                        "GitHub named the account but not its plan: the token cannot read it. GitHub lists Plan under Account permissions only while the token's resource owner is your own account."));
            }
            else
                asks.Add(Refusal("plan", "The plan", me, NeedsPlan));
        }

        // ---- 3. This month's bill ----
        var now = _gate.Now.ToUniversalTime();
        BillingFacts? billing = null;
        if (credential is null)
            asks.Add(new Ask("billing", "This month's usage and bill", AskState.Locked, billNeeds));
        else if (!isOrgOwner && login is not null && !login.Equals(owner, StringComparison.OrdinalIgnoreCase))
            asks.Add(new Ask("billing", "This month's usage and bill", AskState.NotOffered, Note: $"GitHub shows an account's bill only to the account itself, and the token belongs to @{login}."));
        else
        {
            var account = isOrgOwner ? $"/organizations/{owner}" : $"/users/{owner}";
            using var bill = await Call($"{account}/settings/billing/usage?year={now.Year}&month={now.Month}");
            if (bill.Ok)
            {
                billing = ReadBilling(bill.Doc!.RootElement, now.Year, now.Month, facts.FullName);
                asks.Add(new Ask("billing", "This month's usage and bill", AskState.Got));
            }
            else
                asks.Add(Refusal("billing", "This month's usage and bill", bill, billNeeds,
                    notFound: "GitHub answers \"not found\" both when the token lacks the permission and when the account is not on GitHub's current billing platform." +
                              (isOrgOwner ? $" Only owners and billing managers of {owner} can read it." : "")));
        }

        // ---- 4. The Actions cache ----
        CacheFacts? cache = null;
        using (var c = await Call($"/repos/{facts.FullName}/actions/cache/usage"))
        {
            if (c.Ok)
            {
                var root = c.Doc!.RootElement;
                double limit = GitHubPlans.CacheGbPerRepo;
                var limitRead = false;
                if (credential is not null)
                {
                    using var l = await Call($"/repos/{facts.FullName}/actions/cache/storage-limit");
                    if (l.Ok && Num(l.Doc!.RootElement, "max_cache_size_gb") is > 0 and var gb) { limit = gb; limitRead = true; }
                }
                cache = new CacheFacts((long)(Num(root, "active_caches_size_in_bytes") ?? 0), (int)(Num(root, "active_caches_count") ?? 0), limit, limitRead);
                asks.Add(new Ask("cache", "Actions cache", AskState.Got));
            }
            else asks.Add(Refusal("cache", "Actions cache", c, NeedsActions, locked: credential is null));
        }

        // ---- 5. Artifacts ----
        ArtifactFacts? artifacts = null;
        {
            int total = 0;
            var items = new List<ArtifactItem>();
            for (var page = 1; page <= ArtifactPages; page++)
            {
                using var a = await Call($"/repos/{facts.FullName}/actions/artifacts?per_page=100&page={page}");
                if (!a.Ok)
                {
                    if (page == 1) asks.Add(Refusal("artifacts", "Actions artifacts", a, NeedsActions, locked: credential is null));
                    break;
                }
                if (ReadArtifactPage(a.Doc!.RootElement, items) is not { } read) break;
                total = read.Total;
                if (page == 1) asks.Add(new Ask("artifacts", "Actions artifacts", AskState.Got));
                if (items.Count >= total || read.Count < 100) break;
            }
            if (asks.Any(x => x is { Key: "artifacts", State: AskState.Got })) artifacts = SumArtifacts(total, items, now);
        }

        // ---- 5b. How long new artifacts are kept: the repository's own setting ----
        // The setting is not public: without access it is not asked, and the retention is told from the artifacts alone.
        RetentionFacts? retention = null;
        if (credential is null)
            asks.Add(new Ask("retention", RetentionWhat, AskState.Locked, NeedsRetention));
        else
        {
            var (found, ask) = await ReadRetentionAsync(Call, facts.FullName);
            retention = found;
            asks.Add(ask);
        }

        // ---- 6. Workflow runs this month ----
        RunFacts? runs = null;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        using (var r = await Call($"/repos/{facts.FullName}/actions/runs?per_page=100&exclude_pull_requests=true&created=%3E%3D{monthStart:yyyy-MM-dd}"))
        {
            if (r.Ok)
            {
                runs = ReadRuns(r.Doc!.RootElement, monthStart, now);
                asks.Add(new Ask("runs", "Workflow runs this month", AskState.Got));
            }
            else asks.Add(Refusal("runs", "Workflow runs this month", r, NeedsActions, locked: credential is null));
        }

        // ---- 7. The owner's packages ----
        // GitHub lists packages only to a classic token or an OAuth approval with read:packages; a fine-grained token
        // cannot read them at all. Whether the access can is known from what GitHub already said about it, so a call
        // that could only be refused is never made.
        PackagesFacts? packages = null;
        const string PackagesWhat = "The owner's packages";
        if (credential is null)
            asks.Add(new Ask("packages", PackagesWhat, AskState.Locked, GitHubAccess.NeedsPackages));
        else if (tokenKind is "fine-grained" or "app" || tokenKind == "other" && scopes is null)
            asks.Add(new Ask("packages", PackagesWhat, AskState.NotOffered, Note: tokenKind == "fine-grained"
                ? "GitHub does not let a fine-grained token read packages. A classic token with read:packages, or the approval on GitHub, reads them."
                : "GitHub lets only a classic token or the approval on GitHub read packages, and this access is neither."));
        else if (!ReadsPackages(scopes))
            asks.Add(new Ask("packages", PackagesWhat, AskState.Locked, "read:packages",
                scopes is null
                    ? "GitHub listed no scopes for this access, so the packages were not asked for."
                    : $"The access lent carries {scopes}, without read:packages, so the packages were not asked for."));
        else
        {
            // With the bill, the packages of the repositories that hold the most Packages storage rank first among their
            // kind, so the few version reads go where the storage is.
            var (found, ask) = await ReadPackagesAsync(Call, isOrgOwner ? $"/orgs/{owner}" : $"/users/{owner}", facts, now,
                billing is null ? null : r => PackagesGbHours(billing, r));
            packages = found;
            // GitHub lists only the packages the token's account may see: all of them only to the person, or to an
            // owner of the organization (the only ones it shows the plan to). Otherwise the list says whose view it is.
            var view = found is null ? null
                : isOrgOwner ? plan is null ? $"Listed as this token sees them: GitHub lists an organization's private packages only to those given access to them, and only an owner of {owner} is sure to see them all." : null
                : login is null ? "Listed as this token sees them: GitHub did not say whose token it is, and shows another account's private packages only where it was given access."
                : !login.Equals(owner, StringComparison.OrdinalIgnoreCase) ? $"Listed as @{login} sees them: GitHub shows another account's private packages only where it was given access." : null;
            asks.Add(view is null ? ask : ask with { Note = view + (ask.Note is { } n ? " " + n : "") });
        }

        // ---- 8. The account's other repositories with the most artifact storage ----
        // Only access that read the bill knows which they are. Each is read for its live artifacts and its retention
        // setting, so what to clear can be named down to the artifact, wherever in the account it is.
        var accountRepos = new List<AccountRepo>();
        if (billing is not null && credential is not null && AccountRepoPicks(billing, facts) is { Count: > 0 } picks)
        {
            var refused = 0;
            foreach (var (name, gbh) in picks)
            {
                ArtifactFacts? found = null;
                var notes = new List<string>();
                using (var a = await Call($"/repos/{name}/actions/artifacts?per_page=100&page=1"))
                {
                    var items = new List<ArtifactItem>();
                    if (a.Ok && ReadArtifactPage(a.Doc!.RootElement, items) is { } read) found = SumArtifacts(read.Total, items, now);
                    else
                    {
                        if (a.Status is 401 or 403 or 404 && !IsRateLimit(a)) refused++;
                        notes.Add("Its artifacts were not read. " + (Refusal("artifacts", "", a, NeedsActions).Note ?? $"GitHub answered {a.Status}."));
                    }
                }
                var (kept, ask) = await ReadRetentionAsync(Call, name);
                if (kept is null) notes.Add("Its retention setting was not read. " + (ask.Note ?? "GitHub did not answer."));
                accountRepos.Add(new AccountRepo(name, gbh, found, kept, notes.Count > 0 ? string.Join(" ", notes) : null));
            }
            var whole = accountRepos.Count(x => x.Artifacts is not null);
            asks.Add(new Ask("account-repos", "The account's other repositories with the most artifact storage",
                whole > 0 ? AskState.Got : refused > 0 ? AskState.Refused : AskState.Skipped,
                whole == 0 && refused > 0 ? NeedsActions : null,
                $"The bill names {Fmt.N(picks.Count)} other {(picks.Count == 1 ? "repository" : "repositories")} each holding {AccountRepoFrom * 100:0}% or more of the " +
                $"artifact storage; the artifacts of {Fmt.N(whole)} {(whole == 1 ? "was" : "were")} read."));
        }

        _log.LogInformation("Plan and usage read for a GitHub repository in {Calls} calls ({Access} access)", calls, access);
        return new UsageOutcome("ready", "", new UsageSnapshot
        {
            Id = NewKey(),
            OwnerKey = ReportStore.IsValidId(ownerKey) ? ownerKey! : NewKey(),
            Repo = repo,
            At = now,
            Access = credential is null ? "none" : access,
            Facts = facts,
            Asks = asks,
            Calls = calls,
            LastCall = _gate.Now,
            TokenLogin = login,
            Plan = plan,
            Billing = billing,
            Cache = cache,
            Artifacts = artifacts,
            Retention = retention,
            Runs = runs,
            Packages = packages,
            AccountRepos = accountRepos,
            Rate = rate,
            Scopes = scopes,
            TokenExpires = expires,
            TokenKind = tokenKind,
        });

        UsageOutcome Busy() => new("blocked", _gate.Resting("api.github.com") is { } until
            ? $"GitHub asked this host to slow down. Try again after {HostGate.Until(until)}."
            : "GitHub did not answer in time, or this host is busy. Try again in a minute.");
    }

    /// <summary>
    /// Whether an account is an organization, as GitHub shows anyone: it decides which token form fits. Null when
    /// GitHub does not say (no such account, or it was busy).
    /// </summary>
    public async Task<bool?> OwnerIsOrgAsync(string owner, CancellationToken ct)
    {
        if (owner.Length is 0 or > 100 || owner.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) return null;
        using var who = await _api.GitHubAsync($"/users/{owner}", null, ct, Patience);
        return who.Ok ? Str(who.Doc!.RootElement, "type") == "Organization" : null;
    }

    private const string PrivateMessage =
        "GitHub will not show this repository without access. It is private, or the name is misspelt (GitHub answers the same for both).";

    /// <summary>How a refused question is told: what GitHub said, and what to grant for it.</summary>
    internal static Ask Refusal(string key, string what, ApiAnswer answer, string needs, bool locked = false, string? notFound = null)
    {
        if (answer.Status == ApiAnswer.NotAsked)
            return new Ask(key, what, AskState.Skipped, Note: "GitHub was busy, or asked this host to wait. Check again in a minute.");
        // A rate limit is not a refusal: GitHub asked to wait, and the access lent may well have what it needs.
        if (IsRateLimit(answer))
            return new Ask(key, what, AskState.Skipped, Note: "GitHub asked to wait (a rate limit), so this was not answered. Try again in a few minutes; the access lent may already be enough." +
                                                              (answer.Message is { } told ? $" GitHub said: {told}" : ""));
        // Private parts of a public repository: without the visitor's access, a refusal is a lock.
        if (locked && answer.Status is 401 or 403 or 404) return new Ask(key, what, AskState.Locked, needs);
        var said = answer.AcceptedPermissions is { } p ? Permissions(p) : null;
        return answer.Status switch
        {
            401 => new Ask(key, what, AskState.Refused, needs, "GitHub did not accept the token."),
            403 => new Ask(key, what, AskState.Refused, said ?? needs, answer.Message is { } m ? $"GitHub said: {m}" : null),
            404 => new Ask(key, what, AskState.Refused, said ?? needs, notFound ?? "GitHub answered \"not found\", which is also how it says the token may not see this."),
            410 => new Ask(key, what, AskState.NotOffered, Note: "GitHub no longer offers this for the account."),
            _ => new Ask(key, what, AskState.Skipped, Note: $"GitHub answered {answer.Status}." + (answer.Message is { } msg ? $" {msg}" : "")),
        };
    }

    /// <summary>GitHub's way of asking a caller to wait: 429, or 403 with a message about a (primary or secondary) rate limit.</summary>
    internal static bool IsRateLimit(ApiAnswer answer) =>
        answer.Status == 429 || answer.Status == 403 && answer.Message?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// GitHub's <c>X-Accepted-GitHub-Permissions</c> in the words of its token page: <c>plan=read</c> becomes
    /// "Plan: Read-only". Alternatives (separated by <c>;</c>) are joined with "or".
    /// </summary>
    internal static string Permissions(string header) =>
        string.Join(" or ", header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(set => string.Join(" + ", set.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(pair => pair.Split('=', 2) is [var name, var level]
                    ? $"{Title(name)}: {level.ToLowerInvariant() switch { "read" => "Read-only", "write" => "Read and write", "admin" => "Admin", _ => level }}"
                    : Title(pair)))));

    private static string Title(string name) =>
        CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_', ' ').ToLowerInvariant());

    // ---------- retention, and the account's other repositories ----------

    internal const string RetentionWhat = "Artifact and log retention setting";

    /// <summary>
    /// A repository's artifact and log retention setting: how long a new artifact is kept when its upload step sets no
    /// retention-days, and the most the repository may set. GitHub's reference names the repo scope for it.
    /// </summary>
    internal static async Task<(RetentionFacts? Facts, Ask Ask)> ReadRetentionAsync(Func<string, Task<ApiAnswer>> call, string fullName)
    {
        using var r = await call($"/repos/{fullName}/actions/permissions/artifact-and-log-retention");
        if (r.Ok && ReadRetention(r.Doc!.RootElement) is { } found) return (found, new Ask("retention", RetentionWhat, AskState.Got));
        if (r.Ok) return (null, new Ask("retention", RetentionWhat, AskState.Skipped, Note: "GitHub answered without the number of days."));
        return (null, Refusal("retention", RetentionWhat, r, NeedsRetention,
            notFound: "GitHub answered \"not found\". Its reference names the repo scope for this setting; it may also want admin rights on the repository."));
    }

    internal static RetentionFacts? ReadRetention(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && Num(root, "days") is { } days && days is >= 1 and <= 3650
            ? new RetentionFacts((int)days, Num(root, "maximum_allowed_days") is { } max && max is >= 1 and <= 3650 ? (int)max : 0)
            : null;

    /// <summary>
    /// The account's other repositories to read for a closer look: those the bill names with the most artifact storage,
    /// each holding at least <see cref="AccountRepoFrom"/> of it, at most <see cref="AccountRepoReads"/>, the repository
    /// looked at left out (it is read already). A name goes in only as the owner's own repository and a valid name.
    /// </summary>
    internal static IReadOnlyList<(string FullName, double GbHours)> AccountRepoPicks(BillingFacts bill, RepoFacts repo)
    {
        var rows = bill.ByRepository.Where(r => r.Meter == "actions-storage" && r.Quantity > 0).ToList();
        var total = rows.Sum(r => r.Quantity);
        if (total <= 0) return [];
        return rows
            .Select(r => (Name: r.Repository is { } n ? FullNameOf(n, repo.Owner) : null, r.Quantity))
            .Where(x => x.Name is not null && !x.Name.Equals(repo.FullName, StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (FullName: g.Key, GbHours: g.Sum(x => x.Quantity)))
            .Where(x => x.GbHours / total >= AccountRepoFrom)
            .OrderByDescending(x => x.GbHours).ThenBy(x => x.FullName, StringComparer.OrdinalIgnoreCase)
            .Take(AccountRepoReads).ToList();
    }

    /// <summary>A repository as the bill names it (<c>owner/repo</c> or the bare name), as <c>owner/repo</c> when it is the
    /// owner's own and a valid repository name; null otherwise, so nothing else ever goes into a path.</summary>
    internal static string? FullNameOf(string name, string owner)
    {
        var full = name.Contains('/') ? name : $"{owner}/{name}";
        return UsageCommands.IsRepo(full) && full.Split('/')[0].Equals(owner, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>The Packages storage this month's bill puts on a repository (or, for null, on packages linked to none), in GB-hours.</summary>
    internal static double PackagesGbHours(BillingFacts bill, string? repository) =>
        bill.ByRepository.Where(x => x.Meter == "packages-storage" && (repository is null ? x.Repository is null : RepoMatches(x.Repository, repository)))
            .Sum(x => x.Quantity);

    // ---------- reading GitHub's answers ----------

    internal static RepoFacts ReadRepo(JsonElement r, string path)
    {
        var ownerEl = r.TryGetProperty("owner", out var o) && o.ValueKind == JsonValueKind.Object ? o : default;
        var owner = ownerEl.ValueKind == JsonValueKind.Object ? Str(ownerEl, "login") : null;
        var isPrivate = Bool(r, "private");
        return new RepoFacts(
            Str(r, "full_name") ?? path,
            isPrivate,
            Str(r, "visibility") ?? (isPrivate ? "private" : "public"),
            Bool(r, "archived"),
            Bool(r, "fork"),
            (long)(Num(r, "size") ?? 0),
            owner ?? path.Split('/')[0],
            ownerEl.ValueKind == JsonValueKind.Object && Str(ownerEl, "type") == "Organization",
            Str(r, "default_branch"));
    }

    internal static PlanFacts? ReadPlan(JsonElement account, bool organization)
    {
        if (!account.TryGetProperty("plan", out var p) || p.ValueKind != JsonValueKind.Object || Str(p, "name") is not { } name) return null;
        int? I(JsonElement e, string n) => Num(e, n) is { } v ? (int)Math.Min(v, int.MaxValue) : null;
        return new PlanFacts(name, GitHubPlans.FromApiName(name, organization), I(p, "seats"), I(p, "filled_seats"), I(p, "private_repos"),
            Num(account, "disk_usage") is { } d ? (long)d : null);
    }

    /// <summary>
    /// The month's usage report, added up per product and SKU, for the account and for this repository. GitHub
    /// sends a line per day, SKU and repository; the page needs the totals. The same lines also give each repository's
    /// part of each meter (which repository holds the storage) and the storage meter day by day.
    /// </summary>
    internal static BillingFacts ReadBilling(JsonElement root, int year, int month, string fullName)
    {
        var lines = new Dictionary<string, BillLine>(StringComparer.OrdinalIgnoreCase);
        var byRepo = new Dictionary<(string Repo, string Meter), RepoUsage>();
        var days = new SortedDictionary<DateOnly, (double Actions, double Packages)>();
        var repoDays = new Dictionary<(string Repo, DateOnly Day), (string? Name, double Actions, double Packages)>();
        var hoursInMonth = DateTime.DaysInMonth(year, month) * 24.0;
        if (root.TryGetProperty("usageItems", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var product = Str(item, "product") ?? "other";
                var sku = Str(item, "sku") ?? product;
                var unit = Str(item, "unitType") ?? "";
                var quantity = Num(item, "quantity") ?? Num(item, "netQuantity") ?? 0;
                var gross = Money(item, "grossAmount");
                var discount = Money(item, "discountAmount");
                var net = Money(item, "netAmount");
                var repository = Str(item, "repositoryName");
                var mine = RepoMatches(repository, fullName);

                var key = $"{product}\n{sku}\n{unit}";
                var line = lines.TryGetValue(key, out var seen) ? seen : new BillLine(product, sku, unit, 0, 0, 0, 0, 0, 0, 0);
                lines[key] = line with
                {
                    Quantity = line.Quantity + quantity,
                    Gross = line.Gross + gross,
                    Discount = line.Discount + discount,
                    Net = line.Net + net,
                    RepoQuantity = line.RepoQuantity + (mine ? quantity : 0),
                    RepoGross = line.RepoGross + (mine ? gross : 0),
                    RepoNet = line.RepoNet + (mine ? net : 0),
                };

                if (Meter(line) is not { } meter) continue;
                // Storage is counted in GB-hours; a line in GB-months is turned into hours of this month first.
                var amount = UsageReading.Kind(line) == UsageReading.UsageKind.Storage && unit.Contains("month", StringComparison.OrdinalIgnoreCase)
                    ? quantity * hoursInMonth : quantity;
                var slot = (repository ?? "", meter);
                var had = byRepo.TryGetValue(slot, out var r) ? r : new RepoUsage(repository, meter, 0, 0, 0);
                byRepo[slot] = had with { Quantity = had.Quantity + amount, Gross = had.Gross + gross, Net = had.Net + net };

                if (meter is "actions-storage" or "packages-storage" && Date(item, "date") is { } on)
                {
                    var day = DateOnly.FromDateTime(on.UtcDateTime);
                    var d = days.GetValueOrDefault(day);
                    days[day] = meter == "actions-storage" ? (d.Actions + amount, d.Packages) : (d.Actions, d.Packages + amount);
                    var repoDay = (slot.Item1.ToLowerInvariant(), day);
                    (string? Name, double Actions, double Packages) rd = repoDays.TryGetValue(repoDay, out var held) ? held : (repository, 0, 0);
                    repoDays[repoDay] = meter == "actions-storage" ? (rd.Name, rd.Actions + amount, rd.Packages) : (rd.Name, rd.Actions, rd.Packages + amount);
                }
            }
        }
        return new BillingFacts(year, month, lines.Values.OrderBy(l => l.Product, StringComparer.OrdinalIgnoreCase).ThenByDescending(l => l.Gross).ToList())
        {
            ByRepository = byRepo.Values.OrderBy(r => r.Meter, StringComparer.Ordinal).ThenByDescending(r => r.Quantity)
                .ThenBy(r => r.Repository ?? "", StringComparer.OrdinalIgnoreCase).ToList(),
            StorageDays = days.Select(d => new DayStorage(d.Key, d.Value.Actions, d.Value.Packages)).ToList(),
            RepoDays = repoDays.OrderBy(d => d.Key.Day).ThenBy(d => d.Key.Repo, StringComparer.Ordinal)
                .Select(d => new RepoDayStorage(d.Value.Name, d.Key.Day, d.Value.Actions, d.Value.Packages)).ToList(),
        };
    }

    /// <summary>Which meter a line of the bill counts toward, or null for one no finding reads (Codespaces, Copilot and the rest).</summary>
    internal static string? Meter(BillLine line)
    {
        var kind = UsageReading.Kind(line);
        if (UsageReading.IsProduct(line, "lfs"))
            return kind == UsageReading.UsageKind.Storage ? "lfs-storage" : kind == UsageReading.UsageKind.Transfer ? "lfs-bandwidth" : null;
        if (UsageReading.IsProduct(line, "actions"))
            return kind == UsageReading.UsageKind.Storage
                ? line.Sku.Contains("cache", StringComparison.OrdinalIgnoreCase) ? "cache-storage" : "actions-storage"
                : kind == UsageReading.UsageKind.Compute ? "actions-compute" : null;
        if (UsageReading.IsProduct(line, "packages"))
            return kind == UsageReading.UsageKind.Storage ? "packages-storage" : kind == UsageReading.UsageKind.Transfer ? "packages-transfer" : null;
        return null;
    }

    /// <summary>GitHub writes the repository as <c>owner/repo</c> or as the bare name; either matches.</summary>
    internal static bool RepoMatches(string? name, string fullName) =>
        !string.IsNullOrEmpty(name) && (name.Contains('/')
            ? name.Equals(fullName, StringComparison.OrdinalIgnoreCase)
            : name.Equals(fullName[(fullName.IndexOf('/') + 1)..], StringComparison.OrdinalIgnoreCase));

    internal static RunFacts ReadRuns(JsonElement root, DateTimeOffset monthStart, DateTimeOffset now)
    {
        var total = (int)(Num(root, "total_count") ?? 0);
        var days = Enumerable.Range(1, Math.Max(1, now.Day)).ToDictionary(d => d, _ => (Runs: 0, Minutes: 0.0));
        int read = 0, ok = 0, failed = 0, cancelled = 0, other = 0;
        double wall = 0;
        if (root.TryGetProperty("workflow_runs", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var run in list.EnumerateArray())
            {
                read++;
                switch (Str(run, "conclusion"))
                {
                    case "success": ok++; break;
                    case "failure" or "timed_out" or "startup_failure": failed++; break;
                    case "cancelled": cancelled++; break;
                    default: other++; break;
                }
                var created = Date(run, "created_at");
                var minutes = Date(run, "run_started_at") is { } s && Date(run, "updated_at") is { } e && e > s && Str(run, "status") == "completed"
                    ? Math.Min((e - s).TotalMinutes, 24 * 60) : 0;
                wall += minutes;
                if (created is { } c && c >= monthStart && days.TryGetValue(c.UtcDateTime.Day, out var day))
                    days[c.UtcDateTime.Day] = (day.Runs + 1, day.Minutes + minutes);
            }
        }
        return new RunFacts(Math.Max(total, read), read, ok, failed, cancelled, other, Math.Round(wall, 1),
            days.OrderBy(d => d.Key).Select(d => new RunDay(d.Key, d.Value.Runs, Math.Round(d.Value.Minutes, 1))).ToList());
    }

    // ---------- the access lent ----------

    /// <summary>
    /// What kind of credential this is, from the prefix GitHub gives each kind. Only the kind is kept, never the
    /// credential. GitHub lists packages to a classic token (ghp_) and to an OAuth approval (gho_), and to nothing else.
    /// </summary>
    internal static string? KindOf(RepoCredential? credential) =>
        credential is null || !credential.TryGetSecret(out var s) ? null
        : s.StartsWith("github_pat_", StringComparison.Ordinal) ? "fine-grained"
        : s.StartsWith("ghp_", StringComparison.Ordinal) ? "classic"
        : s.StartsWith("gho_", StringComparison.Ordinal) ? "oauth"
        : s.StartsWith("ghu_", StringComparison.Ordinal) || s.StartsWith("ghs_", StringComparison.Ordinal) ? "app"
        : "other";

    /// <summary>Whether the scopes GitHub listed let the access read packages. write:packages includes reading.</summary>
    internal static bool ReadsPackages(string? scopes) =>
        scopes is not null && scopes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(s => s.Equals("read:packages", StringComparison.OrdinalIgnoreCase) || s.Equals("write:packages", StringComparison.OrdinalIgnoreCase));

    // ---------- packages ----------

    /// <summary>
    /// The owner's packages: one list per registry, then the active versions of the first few. GitHub's API gives no
    /// size for a package or a version, so none is read and none is made up.
    /// </summary>
    /// <param name="call">The look's own way of calling: within its budget, and stopped once GitHub says it asks too often.</param>
    /// <param name="account"><c>/users/{owner}</c> or <c>/orgs/{owner}</c>.</param>
    /// <param name="storage">With the bill: the Packages storage it puts on a repository (null: on packages linked to none).
    /// Among packages alike in being billed and private, those of the repositories holding the most rank first.</param>
    internal static async Task<(PackagesFacts? Facts, Ask Ask)> ReadPackagesAsync(Func<string, Task<ApiAnswer>> call, string account, RepoFacts repo, DateTimeOffset now,
        Func<string?, double>? storage = null)
    {
        const string What = "The owner's packages";
        var found = new List<PackageFacts>();
        List<string> read = [], full = [], unread = [];
        var busy = false;
        foreach (var type in PackageTypes)
        {
            using var a = await call($"{account}/packages?package_type={type}&per_page=100");
            if (a.Ok && a.Doc!.RootElement.ValueKind == JsonValueKind.Array)
            {
                read.Add(type);
                var n = 0;
                foreach (var p in a.Doc.RootElement.EnumerateArray())
                {
                    n++;
                    if (ReadPackage(p, type, repo) is { } package) found.Add(package);
                }
                if (n >= 100) full.Add(type);
                continue;
            }
            unread.Add(type);
            if (a.Status == ApiAnswer.NotAsked) { busy = true; continue; }
            // Refused before anything was listed: the same refusal would come for every registry, so ask no more. A rate
            // limit is told as one (Refusal knows it), never as a permission to grant.
            if (read.Count == 0 && (a.Status is 401 or 403 or 404 || IsRateLimit(a))) return (null, Refusal("packages", What, a, GitHubAccess.NeedsPackages));
        }
        if (read.Count == 0)
            return (null, new Ask("packages", What, AskState.Skipped, Note: busy
                ? "GitHub was busy, or this look reached its share of calls. Check again in a minute."
                : "GitHub answered none of the package lists."));

        // Billed first, so the version reads go to what GitHub bills before the free container images, which tend to
        // have the most versions; then private; then, with the bill, those of the repositories holding the most Packages
        // storage; then most versions.
        var weight = found.Select(p => p.Repository).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(r => r ?? "", r => storage?.Invoke(r) ?? 0, StringComparer.OrdinalIgnoreCase);
        var ranked = found.OrderByDescending(p => p.Metered).ThenByDescending(p => p.Private)
            .ThenByDescending(p => p.Metered ? weight[p.Repository ?? ""] : 0).ThenByDescending(p => p.VersionCount)
            .ThenBy(p => p.Type, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        var asked = 0;
        for (var i = 0; i < ranked.Count && asked < PackageVersionReads; i++)
        {
            var p = ranked[i];
            if (p.VersionCount <= 0) continue;
            asked++;
            // The type is the one asked for, never one taken from an answer; the name is escaped whole ('/' becomes %2F).
            using var v = await call($"{account}/packages/{p.Type}/{Uri.EscapeDataString(p.Name)}/versions?per_page=100&state=active");
            if (v.Status == ApiAnswer.NotAsked) break;
            if (v.Ok && v.Doc!.RootElement.ValueKind == JsonValueKind.Array) ranked[i] = p with { Versions = ReadVersions(v.Doc.RootElement, p, now) };
        }

        var notes = new List<string>();
        if (unread.Count > 0) notes.Add($"{read.Count} of {PackageTypes.Count} registries listed; not listed: {string.Join(", ", unread)}.");
        if (full.Count > 0) notes.Add($"The first 100 of {string.Join(", ", full)} were read; there may be more.");
        return (new PackagesFacts(ranked, read, full, unread), new Ask("packages", What, AskState.Got, Note: notes.Count > 0 ? string.Join(" ", notes) : null));
    }

    internal static PackageFacts? ReadPackage(JsonElement p, string type, RepoFacts repo)
    {
        if (p.ValueKind != JsonValueKind.Object || Str(p, "name") is not { } name) return null;
        string? repository = null;
        bool? isPublic = null, archived = null;
        if (p.TryGetProperty("repository", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            repository = Str(r, "full_name");
            if (r.TryGetProperty("private", out var priv) && priv.ValueKind is JsonValueKind.True or JsonValueKind.False) isPublic = priv.ValueKind == JsonValueKind.False;
            else if (repository is not null && repository.Equals(repo.FullName, StringComparison.OrdinalIgnoreCase)) isPublic = !repo.Private;
            if (r.TryGetProperty("archived", out var arch) && arch.ValueKind is JsonValueKind.True or JsonValueKind.False) archived = arch.ValueKind == JsonValueKind.True;
        }
        return new PackageFacts(type, name, Str(p, "visibility") ?? "private", (int)Math.Min(Num(p, "version_count") ?? 0, int.MaxValue),
            repository, isPublic, archived, Date(p, "created_at"), Date(p, "updated_at"), Str(p, "html_url"));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^v?\d+(\.\d+)*-")]
    private static partial System.Text.RegularExpressions.Regex PreRelease();

    internal static PackageVersionFacts ReadVersions(JsonElement list, PackageFacts package, DateTimeOffset now)
    {
        int read = 0, untagged = 0, old = 0, pre = 0, recent = 0;
        DateTimeOffset? newest = null, oldest = null;
        foreach (var v in list.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Object) continue;
            read++;
            var created = Date(v, "created_at");
            if (created is { } c)
            {
                if (c < now.AddDays(-Analysis.PlanHealthRuleBook.OldVersionDays)) old++;
                if (c >= now.AddDays(-30)) recent++;
                if (newest is null || c > newest) newest = c;
                if (oldest is null || c < oldest) oldest = c;
            }
            if (package.IsContainer)
            {
                if (Tags(v) is { } tags && tags == 0) untagged++;
            }
            else if (Str(v, "name") is { } name && PreRelease().IsMatch(name)) pre++;
        }
        return new PackageVersionFacts(read, untagged, old, pre, recent, newest, oldest, package.VersionCount > read);
    }

    /// <summary>How many tags a container version carries, or null when GitHub did not say.</summary>
    private static int? Tags(JsonElement version)
    {
        if (!version.TryGetProperty("metadata", out var m) || m.ValueKind != JsonValueKind.Object) return null;
        foreach (var (kind, field) in new[] { ("container", "tags"), ("docker", "tags"), ("docker", "tag") })
            if (m.TryGetProperty(kind, out var k) && k.ValueKind == JsonValueKind.Object && k.TryGetProperty(field, out var t) && t.ValueKind == JsonValueKind.Array)
                return t.GetArrayLength();
        return null;
    }

    // ---------- artifacts ----------

    private sealed record ArtifactItem(string Name, long Bytes, bool Expired, DateTimeOffset? Created, DateTimeOffset? Expires, long? Run);

    /// <summary>One page of a repository's artifacts, added to <paramref name="items"/>: the total GitHub gives and how many the
    /// page held. Null when the answer is not a list of artifacts.</summary>
    private static (int Total, int Count)? ReadArtifactPage(JsonElement root, List<ArtifactItem> items)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("artifacts", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in list.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object) items.Add(ReadArtifact(item));
        return ((int)Math.Min(Num(root, "total_count") ?? 0, int.MaxValue), list.GetArrayLength());
    }

    private static ArtifactItem ReadArtifact(JsonElement item) => new(
        Str(item, "name") ?? "",
        (long)(Num(item, "size_in_bytes") ?? 0),
        Bool(item, "expired"),
        Date(item, "created_at"),
        Date(item, "expires_at"),
        item.TryGetProperty("workflow_run", out var run) && run.ValueKind == JsonValueKind.Object && Num(run, "id") is { } id ? (long)id : null);

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+")]
    private static partial System.Text.RegularExpressions.Regex Digits();

    /// <summary>An artifact's name with its digits set aside, so a workflow's uploads group together.</summary>
    internal static string Pattern(string name) => Digits().Replace(name, "#");

    /// <summary>The artifacts read, added up: in all, by name pattern, how long they are kept, and what came in lately.</summary>
    private static ArtifactFacts SumArtifacts(int total, List<ArtifactItem> items, DateTimeOffset now)
    {
        var live = items.Where(a => !a.Expired).ToList();
        // What a live artifact has left: the days until it expires on its own (none once that day has passed).
        double Left(ArtifactItem a) => a.Expires is { } e && e > now ? (e - now).TotalDays : 0;
        var groups = items.GroupBy(a => Pattern(a.Name), StringComparer.Ordinal)
            .Select(g => new ArtifactGroup(g.Key, g.Count(a => !a.Expired), g.Where(a => !a.Expired).Sum(a => a.Bytes), g.Count(a => a.Expired),
                g.Max(a => a.Created), g.Where(a => !a.Expired).Min(a => a.Expires), g.Where(a => !a.Expired).Max(a => a.Expires),
                g.Where(a => !a.Expired).Sum(a => a.Bytes * Left(a))))
            .Where(g => g.Live > 0 || g.Expired > 0)
            .OrderByDescending(g => g.LiveBytes).ThenBy(g => g.Pattern, StringComparer.Ordinal).ToList();

        static double? Days(ArtifactItem a) => a.Created is { } c && a.Expires is { } e && e > c ? (e - c).TotalDays : null;
        var kept = live.OrderByDescending(a => a.Created).Select(Days).OfType<double>().Take(20).Order().ToList();
        double? retention = kept.Count == 0 ? null : kept.Count % 2 == 1 ? kept[kept.Count / 2] : (kept[kept.Count / 2 - 1] + kept[kept.Count / 2]) / 2;

        var since = now.AddDays(-RecentDays);
        var recent = items.Where(a => a.Created >= since).ToList();
        var records = live.Where(a => a.Name.EndsWith(".dockerbuild", StringComparison.OrdinalIgnoreCase)).ToList();

        // The same output stored twice in one run: two artifacts of one run within 1% of each other's size, a megabyte or more.
        var runs = items.Where(a => a.Run is not null).GroupBy(a => a.Run!.Value).ToList();
        var doubled = runs.Count(g =>
        {
            var sizes = g.Select(a => a.Bytes).Where(b => b >= 1024 * 1024).Order().ToList();
            return sizes.Zip(sizes.Skip(1)).Any(p => p.Second - p.First <= p.Second / 100);
        });

        return new ArtifactFacts(Math.Max(total, items.Count), items.Count, live.Count, live.Sum(a => a.Bytes), items.Count - live.Count)
        {
            Groups = groups,
            RetentionDays = retention is { } r ? Math.Round(r, 1) : null,
            RecentBytes = recent.Sum(a => a.Bytes),
            RecentCount = recent.Count,
            RecentCut = items.Count > 0 && items.Count < total && recent.Count == items.Count,
            BuildRecords = records.Count,
            BuildRecordsOlderThan3Days = records.Count(a => a.Created < now.AddDays(-3)),
            BuildRecordsKept90Days = records.Count(a => Days(a) >= 89.5),
            RunsRead = runs.Count,
            RunsWithDuplicates = doubled,
            ExpiringWithin7Days = live.Where(a => a.Expires is { } e && e <= now.AddDays(7)).Sum(a => a.Bytes),
            ExpiringWithin30Days = live.Where(a => a.Expires is { } e && e <= now.AddDays(30)).Sum(a => a.Bytes),
            LastExpiry = live.Max(a => a.Expires),
        };
    }

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static decimal Money(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : 0m;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
