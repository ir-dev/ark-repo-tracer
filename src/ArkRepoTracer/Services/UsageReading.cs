using System.Globalization;
using System.Text.RegularExpressions;

namespace ArkRepoTracer.Services;

public enum Tone { Good, Warn, Bad, Locked, None }

/// <summary>
/// One meter on the page: how much of something is used against what the plan includes or what GitHub allows.
/// </summary>
/// <param name="What">One line on what it is, for someone who has never heard of it.</param>
/// <param name="Used">Null when it could not be read (then <paramref name="Needs"/> or <paramref name="Detail"/> says why).</param>
/// <param name="Limit">Null when there is nothing to measure against (the plan is not known).</param>
/// <param name="Pace">For something used up over the month: the share of the month gone. The meter marks it, so running ahead shows.</param>
/// <param name="Marks">Other points on the scale worth a tick, as (fraction of the limit, label).</param>
/// <param name="Source">Where the numbers came from.</param>
public sealed record Gauge(
    string Key, string Title, string What,
    double? Used, double? Limit, string UsedText, string LimitText,
    Tone Tone, string Status,
    double? Pace = null, string? Detail = null, string Source = "", string? Needs = null,
    IReadOnlyList<(double At, string Label)>? Marks = null)
{
    public double Fraction => Used is { } u && Limit is > 0 and var l ? Math.Max(0, u / l) : 0;
}

/// <summary>A row of the plan comparison: a figure per plan, and what this account used, when known.</summary>
public sealed record PlanRow(string Name, string Means, Func<GitHubPlans.Plan, string> Value, string? Yours = null);

/// <summary>
/// What a <see cref="UsageSnapshot"/> means: the meters, the verdict, and the figures for the plan table. Pure: it
/// reads the snapshot and the published allowances, and asks nobody anything.
/// </summary>
public sealed class UsageReading
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public UsageSnapshot Snapshot { get; }
    public DateTimeOffset MonthStart { get; }
    public DateTimeOffset MonthEnd { get; }
    /// <summary>The share of the billing month that has passed, 0 to 1.</summary>
    public double MonthGone { get; }
    public int DaysLeft { get; }

    /// <summary>The plan to measure against: the one GitHub named, or else the one the visitor picked.</summary>
    public GitHubPlans.Plan? Plan => Snapshot.Plan?.Plan ?? Picked;
    /// <summary>
    /// The plan the visitor said the account is on, when GitHub did not say: without access, or with a token that
    /// cannot read the plan. Null whenever GitHub named a plan this page knows: what GitHub says wins.
    /// </summary>
    public GitHubPlans.Plan? Picked { get; }
    /// <summary>Whether the visitor can pick the plan: GitHub did not name one this page knows.</summary>
    public bool CanPick => Snapshot.Plan?.Plan is null;
    public bool IsOrg => Snapshot.Facts.OwnerIsOrg;
    public string PlanName => Snapshot.Plan?.Plan?.Name ?? (Picked is { } k ? $"{k.Name} (your pick)" : Snapshot.Plan is { } p ? $"GitHub plan \"{p.RawName}\"" : "Plan not visible");

    /// <summary>The account as a whole, this month.</summary>
    public IReadOnlyList<Gauge> Account { get; }
    /// <summary>This repository.</summary>
    public IReadOnlyList<Gauge> Repository { get; }
    /// <summary>The lent token's own API allowance, when a token was lent.</summary>
    public Gauge? Token { get; }

    /// <summary>Actions compute this month by runner family: (family, minutes, gross).</summary>
    public IReadOnlyList<(string Family, double Minutes, decimal Gross)> Runners { get; }
    public decimal BilledSoFar { get; }
    public IReadOnlyList<Ask> Locked { get; }

    /// <param name="picked">The plan the visitor picked. Ignored when GitHub named the plan, or when it is not a plan an
    /// account of this kind can be on.</param>
    public UsageReading(UsageSnapshot snapshot, GitHubPlans.Plan? picked = null)
    {
        Snapshot = snapshot;
        Picked = CanPick && picked is not null && picked.ForOrganizations == snapshot.Facts.OwnerIsOrg ? picked : null;
        var at = snapshot.At.ToUniversalTime();
        MonthStart = new DateTimeOffset(at.Year, at.Month, 1, 0, 0, 0, TimeSpan.Zero);
        MonthEnd = MonthStart.AddMonths(1);
        MonthGone = Math.Clamp((at - MonthStart).TotalHours / (MonthEnd - MonthStart).TotalHours, 0, 1);
        DaysLeft = (int)Math.Ceiling((MonthEnd - at).TotalDays);
        Locked = snapshot.Asks.Where(a => a.State is AskState.Locked or AskState.Refused).ToList();

        var lines = snapshot.Billing?.Lines ?? [];
        BilledSoFar = lines.Sum(l => l.Net);
        Runners = lines.Where(l => Kind(l) == UsageKind.Compute && IsProduct(l, "actions"))
            .GroupBy(l => GitHubPlans.Family(l.Sku))
            .Select(g => (g.Key, g.Sum(l => l.Quantity), g.Sum(l => l.Gross)))
            .OrderByDescending(r => r.Item3).ToList();

        Account = BuildAccount(lines).ToList();
        Repository = BuildRepository(lines).ToList();
        Token = BuildToken();
    }

    /// <summary>Hours of the billing month gone when the look was taken (at least one).</summary>
    public double HoursGone => Math.Max(1, (Snapshot.At.ToUniversalTime() - MonthStart).TotalHours);

    /// <summary>Hours in this calendar month, UTC: what GitHub divides a month's GB-hours by.</summary>
    public double HoursInMonth => (MonthEnd - MonthStart).TotalHours;

    // ---------- which repository holds the storage ----------

    /// <summary>One repository's part of the shared storage this month, as averages so far, in GB.</summary>
    /// <param name="Repository">As the bill names it; null for packages linked to no repository.</param>
    /// <param name="Share">Its part of the whole meter, 0 to 1.</param>
    /// <param name="IsThis">The repository this look is about.</param>
    public sealed record RepoStorage(string? Repository, double ActionsGb, double PackagesGb, double ActionsGbHours, double PackagesGbHours, double Share, bool IsThis)
    {
        public double TotalGb => ActionsGb + PackagesGb;
        /// <summary>What it held on the latest whole day of the bill (<see cref="HeldNow"/>), in GB; null without one.</summary>
        public double? HeldActionsGb { get; init; }
        public double? HeldPackagesGb { get; init; }
        /// <summary>What it held on the first day of the month, in GB; null when that day is the latest whole day, or not on the bill.</summary>
        public double? StartActionsGb { get; init; }
        public double? StartPackagesGb { get; init; }
        public double? HeldGb => HeldActionsGb + HeldPackagesGb;
        public double? StartGb => StartActionsGb + StartPackagesGb;
    }

    /// <summary>Where the storage is held and for how long, down to the repository, the artifact name and the package.</summary>
    public UsageTargets Targets => _targets ??= new UsageTargets(this);
    private UsageTargets? _targets;

    /// <summary>The first day of the month on the bill's storage lines, when it is before the latest whole day: what growth is measured from.</summary>
    public DateOnly? StartDay => Snapshot.Billing?.StorageDays.FirstOrDefault() is { } first && HeldNow is { } held && first.Day < held.Day ? first.Day : null;

    /// <summary>
    /// Actions and Packages storage this month by repository, from the bill's lines (GB-hours, averaged over the hours
    /// gone, as the meter is). Empty without the bill.
    /// </summary>
    public IReadOnlyList<RepoStorage> StorageByRepository => _storage ??= BuildStorage();
    private IReadOnlyList<RepoStorage>? _storage;

    private IReadOnlyList<RepoStorage> BuildStorage()
    {
        var rows = Snapshot.Billing?.ByRepository.Where(r => r.Meter is "actions-storage" or "packages-storage").ToList() ?? [];
        var total = rows.Sum(r => r.Quantity);
        // GitHub writes a repository as owner/repo on some lines and by its bare name on others: one repository, one row.
        var owner = Snapshot.Facts.Owner;
        string Key(string? name) => name is null ? "" : UsageTargets.FullName(name, owner).ToLowerInvariant();
        // Each repository's storage on one day, in GB (that day's GB-hours over 24): a repository with no line that day held none.
        var repoDays = Snapshot.Billing?.RepoDays ?? [];
        (double? Actions, double? Packages) On(DateOnly? day, string key)
        {
            if (day is not { } d) return (null, null);
            var lines = repoDays.Where(x => x.Day == d && Key(x.Repository) == key).ToList();
            return (lines.Sum(x => x.ActionsGbHours) / 24, lines.Sum(x => x.PackagesGbHours) / 24);
        }
        var heldDay = HeldNow?.Day;
        var startDay = StartDay;
        return rows.GroupBy(r => Key(r.Repository), StringComparer.Ordinal)
            .Select(g =>
            {
                var actions = g.Where(r => r.Meter == "actions-storage").Sum(r => r.Quantity);
                var packages = g.Where(r => r.Meter == "packages-storage").Sum(r => r.Quantity);
                // The full name as GitHub wrote it where it did; otherwise the bare name with the owner before it.
                var name = g.Key.Length == 0 ? null
                    : g.Select(r => r.Repository!).FirstOrDefault(n => n.Contains('/')) ?? UsageTargets.FullName(g.First().Repository!, owner);
                var held = On(heldDay, g.Key);
                var start = On(startDay, g.Key);
                return new RepoStorage(name, actions / HoursGone, packages / HoursGone, actions, packages, total > 0 ? (actions + packages) / total : 0,
                    PlanUsageService.RepoMatches(name, Snapshot.Facts.FullName))
                {
                    HeldActionsGb = held.Actions, HeldPackagesGb = held.Packages, StartActionsGb = start.Actions, StartPackagesGb = start.Packages,
                };
            })
            .OrderByDescending(r => r.ActionsGbHours + r.PackagesGbHours).ThenBy(r => r.Repository ?? "~", StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The GB held on the shared meter on the latest whole day the bill shows (a day's GB-hours over 24), for Actions
    /// artifacts and for Packages. Today is never taken: it is still accruing, and its GB-hours over 24 would understate
    /// what is held. Null without the bill or without a whole day in it (on the first UTC day of a month).
    /// </summary>
    public (DateOnly Day, double ActionsGb, double PackagesGb)? HeldNow
    {
        get
        {
            var days = Snapshot.Billing?.StorageDays ?? [];
            var today = DateOnly.FromDateTime(Snapshot.At.UtcDateTime);
            var day = days.LastOrDefault(d => d.Day < today);
            return day is null ? null : (day.Day, day.ActionsGbHours / 24, day.PackagesGbHours / 24);
        }
    }

    // ---------- packages ----------

    public Ask? PackagesAsk => Snapshot.Asks.FirstOrDefault(a => a.Key == "packages");

    /// <summary>
    /// Why the package list may leave out some of the owner's private packages; null when it is the owner's own view,
    /// or when no list was read. GitHub lists only the packages the token's account may see: all of a person's to that
    /// person, all of an organization's to its owners. An organization's plan, which GitHub shows only to its owners,
    /// tells an owner's token. Until then, "none of these" in the list is not taken to mean none exists.
    /// </summary>
    public string? PackagesHidden
    {
        get
        {
            var s = Snapshot;
            if (s.Packages is null) return null;
            if (IsOrg)
                return s.Plan is not null ? null
                    : $"Listed as this token sees them: GitHub lists the private packages of @{s.Facts.Owner} only to those given access to them, and nothing told this token to be an owner's (only owners see the plan), so some may be hidden";
            if (s.TokenLogin is { } login && login.Equals(s.Facts.Owner, StringComparison.OrdinalIgnoreCase)) return null;
            return s.TokenLogin is { } other
                ? $"Listed as @{other} sees them: GitHub shows the private packages of @{s.Facts.Owner} only where @{other} was given access, so some may be hidden"
                : $"Listed as this token sees them: GitHub did not say whose token it is, and it shows the private packages of @{s.Facts.Owner} only where that account was given access, so some may be hidden";
        }
    }

    /// <summary>Why the packages are not known, in a few words; null when they were read.</summary>
    public string? PackagesReason => Snapshot.Packages is not null ? null : PackagesAsk switch
    {
        { State: AskState.Locked, Needs: { } needs } => $"needs {needs}",
        { State: AskState.Refused, Needs: { } needs } => $"not granted: {needs}",
        { Note: { Length: > 0 } note } => note,
        _ => "the packages were not read",
    };

    /// <summary>
    /// What Plan health reads about the packages: private packages and their versions, and among the versions read,
    /// the untagged and the old ones, and private packages of public repositories. Null each, with the reason, when the
    /// packages (or the versions) were not read.
    /// </summary>
    public (int? Private, int? Versions, int? Untagged, int? Old, int? LinkedToPublic, string? Reason) PackageCounts
    {
        get
        {
            if (Snapshot.Packages is not { } p) return (null, null, null, null, null, PackagesReason);
            var mine = p.Packages.Where(x => x.Private).ToList();
            // None private in a list that may leave some out is not none: not measured, with why.
            var unseen = PackagesHidden ?? (p.AllTypesRead ? null : $"not every registry was listed (not listed: {string.Join(", ", p.TypesNotRead)})");
            if (mine.Count == 0 && unseen is not null) return (null, null, null, null, null, unseen);
            var containers = mine.Where(x => x.IsContainer).ToList();
            var versioned = mine.Where(x => x.Versions is not null).ToList();
            int? untagged = containers.Count > 0 && containers.All(x => x.Versions is null) ? null : containers.Sum(x => x.Versions?.Untagged ?? 0);
            int? old = mine.Count > 0 && versioned.Count == 0 ? null : versioned.Sum(x => x.Versions!.OlderThan90Days);
            return (mine.Count, mine.Sum(x => x.VersionCount), untagged, old, mine.Count(x => x.RepositoryPublic == true),
                untagged is null || old is null ? "the versions were not read" : null);
        }
    }

    /// <summary>
    /// An estimate of what a billed package takes: its share of the versions of the billed packages linked to its
    /// repository, times the Packages storage the bill measured for that repository this month (average so far). GitHub
    /// gives no package size, so this is the only figure there is, and it is shown as an estimate. Null when the bill or
    /// the repository's storage is not known, and for a package GitHub does not bill.
    /// </summary>
    public double? EstimateGb(PackageFacts package)
    {
        if (!package.Metered || package.Repository is not { } repo || Snapshot.Packages is not { } all || Snapshot.Billing is null) return null;
        var row = StorageByRepository.FirstOrDefault(r => r.Repository is { } name &&
                                                          (name.Equals(repo, StringComparison.OrdinalIgnoreCase) || PlanUsageService.RepoMatches(name, repo)));
        if (row is not { PackagesGb: > 0 }) return null;
        var versions = all.Packages.Where(p => p.Metered && p.Repository is { } r && r.Equals(repo, StringComparison.OrdinalIgnoreCase)).Sum(p => p.VersionCount);
        return versions > 0 ? row.PackagesGb * package.VersionCount / versions : null;
    }

    /// <summary>
    /// The average stored so far this month, in GB, from storage lines of the bill. GitHub counts storage in GB-hours
    /// (a GB kept for an hour); a line in GB-months is turned into hours first.
    /// </summary>
    internal double AverageGb(IEnumerable<BillLine> lines) =>
        lines.Sum(l => l.Unit.Contains("month", StringComparison.OrdinalIgnoreCase) ? l.Quantity * (MonthEnd - MonthStart).TotalHours : l.Quantity) / HoursGone;

    // ---------- the account ----------

    private IEnumerable<Gauge> BuildAccount(IReadOnlyList<BillLine> lines)
    {
        var billing = Snapshot.Billing is not null;
        var billingAsk = Snapshot.Asks.FirstOrDefault(a => a.Key == "billing");
        var plan = Plan;

        // Actions compute: the plan includes an amount of money's worth, spent at each runner's price.
        {
            var compute = lines.Where(l => Kind(l) == UsageKind.Compute && IsProduct(l, "actions")).ToList();
            var gross = compute.Sum(l => l.Gross);
            var net = compute.Sum(l => l.Net);
            var minutes = compute.Sum(l => l.Quantity);
            var limit = plan?.IncludedComputeUsd;
            var detail = billing
                ? $"{Fmt.N((long)Math.Round(minutes))} minutes on GitHub-hosted runners" +
                  (limit is { } inc && gross < inc ? $" · about {Fmt.N((long)((inc - gross) / GitHubPlans.LinuxRate))} Linux minutes left" : "")
                : null;
            yield return Consumable("compute", "Actions compute",
                "Minutes on GitHub-hosted runners in private repositories, priced per runner. Public repositories run free.",
                billing ? (double)gross : null, (double?)limit, Money(gross), limit is { } l ? $"of {Money(l)} included" : "included amount depends on the plan",
                net, detail, billingAsk, "Live from GitHub billing", compute: true);
        }

        // Storage shared by Actions artifacts and GitHub Packages, billed by the GB-hour.
        {
            var storage = lines.Where(l => Kind(l) == UsageKind.Storage && (IsProduct(l, "actions") || IsProduct(l, "packages")) && !l.Sku.Contains("cache", StringComparison.OrdinalIgnoreCase)).ToList();
            var avg = AverageGb(storage);
            yield return Level("storage", "Actions and Packages storage",
                "Workflow artifacts and packages, measured as the average stored over the month so far.",
                billing ? avg : null, plan?.SharedStorageGb, Gb(avg), plan is { } p ? $"of {Mb(p.SharedStorageMb)} included" : "included amount depends on the plan",
                storage.Sum(l => l.Net), billingAsk, "Live from GitHub billing (GB-hours, averaged)");
        }

        // Packages data transfer out.
        {
            var transfer = lines.Where(l => Kind(l) == UsageKind.Transfer && IsProduct(l, "packages")).ToList();
            var gb = transfer.Sum(l => l.Quantity);
            yield return Consumable("packages", "Packages data transfer",
                "Downloads of packages from private repositories. Public packages, and uploads, are free.",
                billing ? gb : null, plan?.PackagesTransferGb, Gb(gb), plan is { } p ? $"of {Gb(p.PackagesTransferGb)} included" : "included amount depends on the plan",
                transfer.Sum(l => l.Net), null, billingAsk, "Live from GitHub billing");
        }

        // Git LFS storage and bandwidth.
        {
            var lfs = lines.Where(l => IsProduct(l, "lfs")).ToList();
            var stored = lfs.Where(l => Kind(l) == UsageKind.Storage).ToList();
            var avg = AverageGb(stored);
            yield return Level("lfs-storage", "Git LFS storage",
                "Large files kept outside the repository with Git LFS, as the average stored this month.",
                billing ? avg : null, plan?.LfsStorageGib, Gb(avg), plan is { } p ? $"of {Gb(p.LfsStorageGib)} included" : "included amount depends on the plan",
                stored.Sum(l => l.Net), billingAsk, "Live from GitHub billing (GB-hours, averaged)");

            var moved = lfs.Where(l => Kind(l) == UsageKind.Transfer).ToList();
            var gb = moved.Sum(l => l.Quantity);
            yield return Consumable("lfs-bandwidth", "Git LFS bandwidth",
                "Large files downloaded through Git LFS this month.",
                billing ? gb : null, plan?.LfsBandwidthGib, Gb(gb), plan is { } p2 ? $"of {Gb(p2.LfsBandwidthGib)} included" : "included amount depends on the plan",
                moved.Sum(l => l.Net), null, billingAsk, "Live from GitHub billing");
        }

        // Codespaces: a free quota for personal accounts only.
        if (!IsOrg)
        {
            var cs = lines.Where(l => IsProduct(l, "codespaces")).ToList();
            var coreHours = cs.Where(l => Kind(l) == UsageKind.Compute).Sum(l => l.Quantity * Cores(l.Sku));
            yield return Consumable("codespaces", "Codespaces compute",
                "Cloud development machines, counted in core hours: a 2-core machine for one hour is 2.",
                billing ? coreHours : null, plan?.CodespacesCoreHours, $"{coreHours.ToString("0.#", Inv)} core h",
                plan?.CodespacesCoreHours is { } q ? $"of {q:0} core hours included" : "included amount depends on the plan",
                cs.Where(l => Kind(l) == UsageKind.Compute).Sum(l => l.Net), null, billingAsk, "Live from GitHub billing");
        }

        // Seats, for an organization on a paid plan.
        if (Snapshot.Plan is { Seats: > 0 and var seats, FilledSeats: var filled })
        {
            var f = (filled ?? 0) / (double)seats;
            yield return new Gauge("seats", "Seats", "Members who take up a paid seat, against the seats bought.",
                filled ?? 0, seats, Fmt.N(filled ?? 0), $"of {Fmt.N(seats)} seats", f >= 1 ? Tone.Warn : Tone.Good,
                f >= 1 ? "Every seat is taken" : $"{Fmt.N(seats - (filled ?? 0))} free", Source: "Live from GitHub (the organization's plan)");
        }
    }

    // ---------- the repository ----------

    private IEnumerable<Gauge> BuildRepository(IReadOnlyList<BillLine> lines)
    {
        var facts = Snapshot.Facts;

        // Size against GitHub's advice: ideally under 1 GB, and under 5 GB strongly recommended.
        {
            var gb = facts.SizeKb / (1024.0 * 1024);
            var (tone, status) = gb < GitHubPlans.RepoIdealGb ? (Tone.Good, "Comfortable")
                : gb < GitHubPlans.RepoStrongGb ? (Tone.Warn, $"Above GitHub's ideal of {GitHubPlans.RepoIdealGb:0} GB")
                : (Tone.Bad, $"Past GitHub's {GitHubPlans.RepoStrongGb:0} GB recommendation");
            yield return new Gauge("size", "Repository size", "Everything git keeps for this repository, all history included.",
                gb, GitHubPlans.RepoStrongGb, Fmt.Bytes(facts.SizeKb * 1024), $"of {GitHubPlans.RepoStrongGb:0} GB GitHub recommends at most",
                tone, status, Source: "GitHub's repository facts (refreshed by GitHub from time to time)",
                Marks: [(GitHubPlans.RepoIdealGb / GitHubPlans.RepoStrongGb, $"{GitHubPlans.RepoIdealGb:0} GB ideal")]);
        }

        // Actions cache, against this repository's limit.
        if (Snapshot.Cache is { } cache)
        {
            var gb = cache.Bytes / (1024.0 * 1024 * 1024);
            var f = gb / cache.LimitGb;
            var (tone, status) = f >= 1 ? (Tone.Warn, "Full: the oldest caches are being evicted")
                : f >= 0.85 ? (Tone.Warn, "Nearly full")
                : (Tone.Good, cache.Count == 0 ? "Empty" : "Plenty of room");
            yield return new Gauge("cache", "Actions cache", "Dependencies and build outputs workflows keep between runs.",
                gb, cache.LimitGb, Fmt.Bytes(cache.Bytes), $"of {cache.LimitGb:0.#} GB" + (cache.LimitRead ? " (this repository's limit)" : ""),
                tone, status, Detail: $"{Fmt.Count(cache.Count, "cache")}. Past the limit GitHub evicts the least recently used; it bills only if the limit was raised.",
                Source: "Live from GitHub (refreshed about every five minutes)");
        }
        else yield return Missing("cache", "Actions cache", "Dependencies and build outputs workflows keep between runs.", $"of {GitHubPlans.CacheGbPerRepo:0} GB");

        // Artifacts kept by this repository, against the storage the plan includes for the whole account.
        if (Snapshot.Artifacts is { } a)
        {
            var gb = a.LiveBytes / (1024.0 * 1024 * 1024);
            var limit = Plan?.SharedStorageGb;
            var f = limit is > 0 ? gb / limit.Value : 0;
            var partial = a.Read < a.Total ? $" (the newest {Fmt.N(a.Read)} of {Fmt.N(a.Total)} read)" : "";
            yield return new Gauge("artifacts", "Artifacts of this repository", "Files workflows saved, until they expire. They count toward the account's storage.",
                gb, limit, Fmt.Bytes(a.LiveBytes), Plan is { } sp ? $"of {Mb(sp.SharedStorageMb)} the plan includes for the whole account" : "kept now",
                limit is null ? Tone.None : f >= 1 ? Tone.Bad : f >= 0.8 ? Tone.Warn : Tone.Good,
                limit is null ? $"{Fmt.Count(a.Live, "artifact")} kept" : f >= 1 ? "More than the plan includes" : f >= 0.8 ? "Getting close" : "Plenty of room",
                Detail: $"{Fmt.Count(a.Live, "artifact")} kept, {Fmt.N(a.Expired)} expired{partial}.", Source: "Live from GitHub");
        }
        else yield return Missing("artifacts", "Artifacts of this repository", "Files workflows saved, until they expire.", "kept now");

        // This repository's share of the month's Actions compute.
        {
            var compute = lines.Where(l => Kind(l) == UsageKind.Compute && IsProduct(l, "actions")).ToList();
            if (Snapshot.Billing is not null)
            {
                var mine = compute.Sum(l => l.RepoGross);
                var all = compute.Sum(l => l.Gross);
                var share = all > 0 ? (double)(mine / all) : 0;
                yield return new Gauge("repo-compute", "This repository's Actions compute", "Its part of the account's Actions compute this month.",
                    (double)mine, all > 0 ? (double)all : null, Money(mine), all > 0 ? $"of {Money(all)} across the account" : "nothing used across the account yet",
                    Tone.None, all > 0 ? $"{share * 100:0}% of the account's" : "Nothing yet",
                    Detail: $"{Fmt.N((long)Math.Round(compute.Sum(l => l.RepoQuantity)))} minutes" + (Snapshot.Facts.Private ? "" : ". A public repository runs free on standard runners."),
                    Source: "Live from GitHub billing");
            }
        }
    }

    private Gauge? BuildToken()
    {
        if (!Snapshot.Lent || Snapshot.Rate is not { } rate || rate.Limit <= 0) return null;
        var f = rate.Remaining / (double)rate.Limit;
        // The bar fills with what was used, like every other meter; the number is what is left.
        return new Gauge("rate", "Your token's API allowance", "Requests the token may make to GitHub's API this hour, for any tool that uses it.",
            Math.Max(0, rate.Limit - rate.Remaining), rate.Limit, Fmt.N(rate.Remaining), $"of {Fmt.N(rate.Limit)} left this hour",
            f < 0.1 ? Tone.Warn : Tone.Good, f < 0.1 ? "Nearly spent" : "Plenty left",
            Detail: $"Renews at {rate.Reset.UtcDateTime.ToString("HH:mm", Inv)} UTC. This look used {Fmt.Count(Snapshot.Calls, "request")}.",
            Source: "Live from GitHub (rate-limit headers)");
    }

    // ---------- judging a meter ----------

    /// <summary>Something used up over the month: judged against the limit and against the pace of the month.</summary>
    private Gauge Consumable(string key, string title, string what, double? used, double? limit, string usedText, string limitText,
        decimal billed, string? detail, Ask? ask, string source, bool compute = false)
    {
        if (used is null) return Unread(key, title, what, limit, limitText, ask);
        var (tone, status) = Judge(used.Value, limit, billed, MonthGone, compute);
        return new Gauge(key, title, what, used, limit, usedText, limitText, tone, status, MonthGone, detail, source + Since(limit));
    }

    /// <summary>Something stored: judged by how full it is, without the month's pace.</summary>
    private Gauge Level(string key, string title, string what, double? used, double? limit, string usedText, string limitText, decimal billed, Ask? ask, string source)
    {
        if (used is null) return Unread(key, title, what, limit, limitText, ask);
        var (tone, status) = Judge(used.Value, limit, billed, null, compute: false);
        return new Gauge(key, title, what, used, limit, usedText, limitText, tone, status, null, null, source + Since(limit));
    }

    private static string Since(double? limit) => limit is null ? "" : $" · allowance as GitHub publishes it, checked {GitHubPlans.Checked.ToString("d MMM yyyy", Inv)}";

    /// <summary>
    /// good, warn or bad, with words for it. Anything billed is "over". Running ahead of the month is a warning, with
    /// the day it would run out. For Actions compute, GitHub counts free public-repository minutes in the same total,
    /// so a total past the allowance with nothing billed is reported as exactly that.
    /// </summary>
    internal (Tone, string) Judge(double used, double? limit, decimal billed, double? pace, bool compute)
    {
        if (billed > 0) return (Tone.Bad, $"Over the included amount: {Money(billed)} billed so far");
        if (limit is not > 0) return (Tone.None, used > 0 ? "Used this month" : "Nothing used yet");
        var f = used / limit.Value;
        if (f >= 1) return compute ? (Tone.Warn, "Past the included amount, nothing billed yet") : (Tone.Bad, "All of the included amount is used");
        if (pace is > 0.03 and var p && f > p * 1.05 && f > 0.1)
        {
            var runsOut = MonthStart + TimeSpan.FromHours((Snapshot.At.ToUniversalTime() - MonthStart).TotalHours / f);
            if (runsOut < MonthEnd) return (Tone.Warn, $"On pace to run out around {runsOut.UtcDateTime.ToString("d MMM", Inv)}");
        }
        if (f >= 0.8) return (Tone.Warn, "Getting close");
        return (Tone.Good, used <= 0 ? "Nothing used yet" : "Plenty of room");
    }

    private Gauge Unread(string key, string title, string what, double? limit, string limitText, Ask? ask) => ask?.State switch
    {
        AskState.Locked => new Gauge(key, title, what, null, limit, "—", limitText, Tone.Locked, "Needs access", Needs: ask.Needs),
        AskState.Refused => new Gauge(key, title, what, null, limit, "—", limitText, Tone.Locked, "Not granted", Needs: ask.Needs, Detail: ask.Note),
        _ => new Gauge(key, title, what, null, limit, "—", limitText, Tone.None, "Not available", Detail: ask?.Note),
    };

    private Gauge Missing(string key, string title, string what, string limitText) =>
        Unread(key, title, what, null, limitText, Snapshot.Asks.FirstOrDefault(a => a.Key == key));

    // ---------- the verdict ----------

    /// <summary>One sentence on where the account stands.</summary>
    public string Verdict
    {
        get
        {
            var all = Account.Concat(Repository).ToList();
            var bad = all.Where(g => g.Tone == Tone.Bad).ToList();
            var warn = all.Where(g => g.Tone == Tone.Warn).ToList();
            var flagged = bad.Concat(warn).ToList();
            var named = string.Join("; ", flagged.Take(3).Select(g => $"{g.Title} ({char.ToLowerInvariant(g.Status[0])}{g.Status[1..]})")) +
                        (flagged.Count > 3 ? $"; and {flagged.Count - 3} more below" : "");
            var lend = Picked is { } k
                ? $"Lend read access to see this month's usage against what {k.Name} includes."
                : "Lend read access to see the plan and this month's usage against it.";
            if (Snapshot.Billing is null && Snapshot.Plan is null)
                return flagged.Count == 0
                    ? $"The repository itself is in good shape. {lend}"
                    : $"{Things(flagged.Count)} in the repository itself: {named}. {lend}";
            if (flagged.Count == 0)
                return Plan is { } p
                    ? $"Everything is inside {p.Name}'s included usage{(Picked is null ? "" : " (the plan you picked)")}, with {Fmt.Count(DaysLeft, "day")} of the month to go."
                    : $"Nothing is close to a limit, with {Fmt.Count(DaysLeft, "day")} of the month to go.";
            return $"{Things(flagged.Count)}: {named}.";
        }
    }

    /// <summary>
    /// What Plan health reads (see <see cref="Analysis.PlanHealth"/>): the bill's lines, the same ones the account's
    /// meters are drawn from, against the plan. Without the bill every line is null, with GitHub's reason, and Plan health
    /// says nothing. A plan the visitor picked gives the included amounts, and says so in the plan's name.
    /// </summary>
    public Analysis.PlanHealthInputs HealthInputs(int? privatePackages = null, int? privateVersions = null, int? untagged = null,
        int? olderThan90Days = null, int? linkedToPublic = null, string? packagesReason = null)
    {
        var plan = Plan;
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        var billingAsk = Snapshot.Asks.FirstOrDefault(a => a.Key == "billing");
        var bill = Snapshot.Billing;
        if (bill is null)
        {
            var why = billingAsk switch
            {
                { State: AskState.Locked } => "needs access",
                { State: AskState.Refused, Needs: { } needs } => $"not granted: {needs}",
                { Note: { Length: > 0 } note } => note,
                _ => "the bill was not read",
            };
            foreach (var key in new[] { "BilledUsd", "SharedStorageGb", "PackagesStorageGb", "ComputeUsd", "LfsStorageGb", "LfsBandwidthGb", "PackagesTransferGb" })
                reasons[key] = why;
        }
        if (plan is null) reasons["PlanName"] = "GitHub did not name the plan, and none was picked";
        var packagesWhy = packagesReason ?? "the packages were not read";
        foreach (var (key, value) in new (string, int?)[] { ("PrivatePackages", privatePackages), ("PrivatePackageVersions", privateVersions),
                     ("UntaggedVersions", untagged), ("VersionsOlderThan90Days", olderThan90Days), ("PrivatePackagesLinkedToPublicRepos", linkedToPublic) })
            if (value is null) reasons[key] = packagesWhy;

        var lines = bill?.Lines ?? [];
        var storage = lines.Where(l => Kind(l) == UsageKind.Storage && (IsProduct(l, "actions") || IsProduct(l, "packages")) && !l.Sku.Contains("cache", StringComparison.OrdinalIgnoreCase)).ToList();
        var lfs = lines.Where(l => IsProduct(l, "lfs")).ToList();
        double? Read(Func<double> f) => bill is null ? null : f();
        return new Analysis.PlanHealthInputs
        {
            PlanKnown = plan is not null,
            PlanName = plan is null ? null : PlanName,
            MonthGone = MonthGone,
            SharedStorageGb = Read(() => AverageGb(storage)),
            SharedStorageIncludedGb = plan?.SharedStorageGb,
            PackagesStorageGb = Read(() => AverageGb(storage.Where(l => IsProduct(l, "packages")))),
            ComputeUsd = bill is null ? null : lines.Where(l => Kind(l) == UsageKind.Compute && IsProduct(l, "actions")).Sum(l => l.Gross),
            ComputeIncludedUsd = plan?.IncludedComputeUsd,
            BilledUsd = bill is null ? null : BilledSoFar,
            LfsStorageGb = Read(() => AverageGb(lfs.Where(l => Kind(l) == UsageKind.Storage))),
            LfsStorageIncludedGb = plan?.LfsStorageGib,
            LfsBandwidthGb = Read(() => lfs.Where(l => Kind(l) == UsageKind.Transfer).Sum(l => l.Quantity)),
            LfsBandwidthIncludedGb = plan?.LfsBandwidthGib,
            PackagesTransferGb = Read(() => lines.Where(l => Kind(l) == UsageKind.Transfer && IsProduct(l, "packages")).Sum(l => l.Quantity)),
            PackagesTransferIncludedGb = plan?.PackagesTransferGb,
            PrivatePackages = privatePackages,
            PrivatePackageVersions = privateVersions,
            UntaggedVersions = untagged,
            VersionsOlderThan90Days = olderThan90Days,
            PrivatePackagesLinkedToPublicRepos = linkedToPublic,
            Reasons = reasons,
        };
    }

    /// <summary>Plan health for this look: a status (on track, watch, over), never a grade, never stored. The package counts
    /// come from the look's packages, when the access lent could read them.</summary>
    public Analysis.PlanHealthCard Health => _health ??= Analysis.PlanHealth.Score(HealthInputsWithPackages());

    /// <summary>The bill's lines and the plan, as <see cref="HealthInputs"/>, with the package counts of this look.</summary>
    public Analysis.PlanHealthInputs HealthInputsWithPackages()
    {
        var p = PackageCounts;
        return HealthInputs(p.Private, p.Versions, p.Untagged, p.Old, p.LinkedToPublic, p.Reason ?? PackagesReason);
    }
    private Analysis.PlanHealthCard? _health;

    public Tone VerdictTone
    {
        get
        {
            var all = Account.Concat(Repository).ToList();
            return all.Any(g => g.Tone == Tone.Bad) ? Tone.Bad : all.Any(g => g.Tone == Tone.Warn) ? Tone.Warn : Snapshot.Billing is null && Snapshot.Plan is null ? Tone.Locked : Tone.Good;
        }
    }

    private static string Things(int n) => n == 1 ? "One thing needs attention" : $"{n} things need attention";

    // ---------- the plan table ----------

    /// <summary>The rows of the plan comparison, with this month's use beside them when the bill was read.</summary>
    public IReadOnlyList<PlanRow> PlanRows
    {
        get
        {
            string? Used(string key) => Account.FirstOrDefault(g => g.Key == key) is { Used: not null } g ? g.UsedText : null;
            var rows = new List<PlanRow>
            {
                new("Actions compute", "Each month, on GitHub-hosted runners in private repositories",
                    p => $"{Money(p.IncludedComputeUsd)} ≈ {Fmt.N(p.LinuxMinutes)} Linux min", Used("compute")),
                new("Actions and Packages storage", "Artifacts and packages, shared", p => Mb(p.SharedStorageMb), Used("storage")),
                new("Packages data transfer", "Each month", p => Gb(p.PackagesTransferGb), Used("packages")),
                new("Git LFS storage", "", p => Gb(p.LfsStorageGib), Used("lfs-storage")),
                new("Git LFS bandwidth", "Each month", p => Gb(p.LfsBandwidthGib), Used("lfs-bandwidth")),
            };
            if (!IsOrg)
                rows.Add(new("Codespaces", "Each month, personal accounts only",
                    p => p.CodespacesCoreHours is { } h ? $"{h:0} core h · {p.CodespacesStorageGbMonth:0} GB-month" : "—", Used("codespaces")));
            rows.Add(new("Concurrent jobs", "GitHub-hosted runners at once (macOS)", p => $"{p.ConcurrentJobs} ({p.ConcurrentMacJobs} macOS)"));
            rows.Add(new("Actions cache", "Per repository", _ => $"{GitHubPlans.CacheGbPerRepo:0} GB", Snapshot.Cache is { } c ? Fmt.Bytes(c.Bytes) + " here" : null));
            return rows;
        }
    }

    // ---------- reading the bill ----------

    internal enum UsageKind { Compute, Storage, Transfer, Other }

    /// <summary>
    /// What a line of the bill measures, from its unit: minutes or hours are compute, GB-hours (or GB-months) are
    /// storage, plain gigabytes are data moved. GitHub's spelling of units varies, so only the letters are compared.
    /// </summary>
    internal static UsageKind Kind(BillLine line)
    {
        var u = Regex.Replace(line.Unit.ToLowerInvariant(), "[^a-z]", "");
        if (u.Contains("minute") || u is "min" or "mins" || u.Contains("hour") && !u.Contains("gigabyte") && !u.StartsWith("gb")) return UsageKind.Compute;
        if (u.Contains("gigabytehour") || u.Contains("gbhour") || u.Contains("gigabytemonth") || u.Contains("gbmonth")) return UsageKind.Storage;
        if (u.Contains("gigabyte") || u is "gb" or "gbs" or "gib") return UsageKind.Transfer;
        return UsageKind.Other;
    }

    /// <summary>Products are matched on their letters only: "Git LFS", "git_lfs" and "gitlfs" are one product.</summary>
    internal static bool IsProduct(BillLine line, string product) =>
        Regex.Replace(line.Product.ToLowerInvariant(), "[^a-z]", "").Contains(product);

    /// <summary>The cores of a Codespaces machine, from its SKU ("…_4_core" is 4). One when the SKU does not say.</summary>
    internal static double Cores(string sku) =>
        Regex.Match(sku, @"(\d+)\s*[-_ ]?core", RegexOptions.IgnoreCase) is { Success: true } m ? double.Parse(m.Groups[1].Value, Inv) : 1;

    public static string Money(decimal v) => v.ToString(v >= 100 ? "$#,0" : "$#,0.00", Inv);

    /// <summary>An allowance GitHub states in MB: 500 MB, 1 GB, 50 GB.</summary>
    public static string Mb(int mb) => Fmt.Bytes(mb * 1024L * 1024);

    public static string Gb(double gb) => gb switch
    {
        <= 0 => "0 GB",
        < 1 => $"{(gb * 1024).ToString("0", Inv)} MB",
        < 10 => $"{gb.ToString("0.##", Inv)} GB",
        _ => $"{gb.ToString("0.#", Inv)} GB",
    };

    /// <summary>The quantity of a bill line in its own unit, written for people.</summary>
    public static string Quantity(BillLine line, double quantity) => Kind(line) switch
    {
        UsageKind.Compute when Regex.Replace(line.Unit.ToLowerInvariant(), "[^a-z]", "").Contains("minute") => $"{Fmt.N((long)Math.Round(quantity))} min",
        UsageKind.Compute => $"{quantity.ToString("0.#", Inv)} h",
        UsageKind.Storage => $"{quantity.ToString("#,0.#", Inv)} GB-h",
        UsageKind.Transfer => Gb(quantity),
        _ => $"{quantity.ToString("#,0.##", Inv)} {line.Unit}".Trim(),
    };
}
