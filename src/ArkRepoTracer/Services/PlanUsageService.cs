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

public sealed record BillingFacts(int Year, int Month, IReadOnlyList<BillLine> Lines);

/// <param name="LimitRead">The limit came from the repository's own setting; otherwise it is GitHub's default.</param>
public sealed record CacheFacts(long Bytes, int Count, double LimitGb, bool LimitRead);

/// <param name="Read">How many of <paramref name="Total"/> were read (the first pages only).</param>
public sealed record ArtifactFacts(int Total, int Read, int Live, long LiveBytes, int Expired);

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
    public RunFacts? Runs { get; init; }

    /// <summary>The lent token's own rate-limit window, as of the last call. Never this host's.</summary>
    public RateWindow? Rate { get; init; }
    /// <summary>The scopes of a classic token or a one-time approval, as GitHub listed them.</summary>
    public string? Scopes { get; init; }
    public string? TokenExpires { get; init; }

    public bool Lent => Access != "none";
}

/// <param name="Status">ready (with a snapshot) · auth (access is needed, or the access lent was refused) · blocked</param>
/// <param name="OwnerIsOrg">For "auth": whether the owner is an organization, so the access asked for fits; null when not known.</param>
public sealed record UsageOutcome(string Status, string Message, UsageSnapshot? Snapshot = null, bool? OwnerIsOrg = null, string? Owner = null, bool TokenRefused = false);

/// <summary>
/// Asks GitHub what a repository's owner is on (the plan) and how much of it is used this month, and what the
/// repository itself takes up. About eight API calls a look, through the same polite gate as everything else (one at
/// a time, a second apart, none while GitHub asks for room), so a look takes around ten seconds. Every question is
/// written down with its answer, so the page can say what it saw, what it was refused, and what to grant.
/// </summary>
public sealed class PlanUsageService
{
    /// <summary>How long a visitor's look stands in line for GitHub, per call. Traces in the background share the line.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Artifacts are listed a hundred at a time; this many pages at most.</summary>
    private const int ArtifactPages = 2;

    /// <summary>
    /// The most calls one look makes. It holds api.github.com's one-call-a-second line while it runs, so other
    /// visitors' traces and looks wait behind it: past this, the rest is shown as not asked.
    /// </summary>
    public const int MaxCalls = 24;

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

        // Once GitHub has said this caller asks too often, the look asks nothing more: the rest is shown as not asked.
        var stopped = false;
        async Task<ApiAnswer> Call(string pathAndQuery)
        {
            if (stopped || calls >= MaxCalls) return new ApiAnswer(ApiAnswer.NotAsked, null);
            if (credential is null && _gate.OwnRemaining("api.github.com") is < Reserve) return new ApiAnswer(ApiAnswer.NotAsked, null);
            var answer = await _api.GitHubAsync(pathAndQuery, credential, ct, Patience);
            if (answer.Status != ApiAnswer.NotAsked) calls++;
            if (answer.Status == 429 || answer.Status == 403 && answer.Message?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true) stopped = true;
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
            int total = 0, read = 0, live = 0, expired = 0;
            long bytes = 0;
            for (var page = 1; page <= ArtifactPages; page++)
            {
                using var a = await Call($"/repos/{facts.FullName}/actions/artifacts?per_page=100&page={page}");
                if (!a.Ok)
                {
                    if (page == 1) asks.Add(Refusal("artifacts", "Actions artifacts", a, NeedsActions, locked: credential is null));
                    break;
                }
                var root = a.Doc!.RootElement;
                total = (int)(Num(root, "total_count") ?? 0);
                if (!root.TryGetProperty("artifacts", out var list) || list.ValueKind != JsonValueKind.Array) break;
                foreach (var item in list.EnumerateArray())
                {
                    read++;
                    if (Bool(item, "expired")) expired++;
                    else { live++; bytes += (long)(Num(item, "size_in_bytes") ?? 0); }
                }
                if (page == 1) asks.Add(new Ask("artifacts", "Actions artifacts", AskState.Got));
                if (read >= total || list.GetArrayLength() < 100) break;
            }
            if (asks.Any(x => x is { Key: "artifacts", State: AskState.Got })) artifacts = new ArtifactFacts(total, read, live, bytes, expired);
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
            Runs = runs,
            Rate = rate,
            Scopes = scopes,
            TokenExpires = expires,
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
    /// sends a line per day, SKU and repository; the page needs the totals.
    /// </summary>
    internal static BillingFacts ReadBilling(JsonElement root, int year, int month, string fullName)
    {
        var lines = new Dictionary<string, BillLine>(StringComparer.OrdinalIgnoreCase);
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
                var mine = RepoMatches(Str(item, "repositoryName"), fullName);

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
            }
        }
        return new BillingFacts(year, month, lines.Values.OrderBy(l => l.Product, StringComparer.OrdinalIgnoreCase).ThenByDescending(l => l.Gross).ToList());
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
