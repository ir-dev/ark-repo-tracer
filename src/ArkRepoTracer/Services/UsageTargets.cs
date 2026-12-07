namespace ArkRepoTracer.Services;

/// <summary>
/// Where the account's storage is held, and for how long: pinned down to the repository, the artifact name and the
/// package. The bill names a repository for each of its lines, so with access that reads it the storage is known by
/// repository, exactly; the artifacts read (of the repository looked at, and of the account's others that hold the
/// most) name what is in it and when it expires; the package list names the billed packages of each repository. GitHub
/// gives no size for a package, so a package is named by its repository's measured storage and its versions, never by a
/// size made up for it.
/// <para>Pure: it reads the look and asks nobody anything. Like the rest of the look, it is never stored.</para>
/// </summary>
public sealed class UsageTargets
{
    private const double GiB = 1024.0 * 1024 * 1024;

    /// <summary>A repository whose artifacts were read.</summary>
    /// <param name="BillGb">Its artifact storage this month on the bill, as an average so far; null without the bill.</param>
    /// <param name="HeldGb">What it held on the latest whole day of the bill; null without one.</param>
    /// <param name="Counts">Its artifacts count against the storage: it is private, or the bill shows storage for it.</param>
    /// <param name="Note">What of it was not read, and why.</param>
    public sealed record ArtifactRepo(string FullName, bool IsThis, bool Counts, double? BillGb, double? HeldGb, ArtifactFacts Artifacts, RetentionFacts? Retention, string? Note)
    {
        /// <summary>The retention in force: the repository's setting when it was read, else as told from its newest artifacts.</summary>
        public double? RetentionDays => Retention?.Days ?? Artifacts.RetentionDays;
        public bool RetentionRead => Retention is not null;
    }

    /// <summary>One artifact name pattern of one repository, with what deleting it now would spare.</summary>
    /// <param name="Leftover">Nothing has uploaded it for <see cref="PlanUsageService.RecentDays"/> days or more: a workflow that no longer uploads it left it behind.</param>
    public sealed record ArtifactTarget(string Repository, bool IsThis, ArtifactGroup Group, bool Leftover)
    {
        /// <summary>The storage deleting it now spares, in GB-months (GB kept for a 30-day month), before it would go on its own.</summary>
        public double SparedGbMonths => Group.ByteDaysLeft / GiB / 30;
    }

    /// <summary>A repository the bill puts Packages storage on, with the billed private packages linked to it, most versions first.</summary>
    /// <param name="Repository">As the bill names it; null for packages linked to no repository.</param>
    public sealed record PackageRepo(string? Repository, bool IsThis, double AverageGb, double Share, double? HeldGb, double? StartGb, IReadOnlyList<PackageFacts> Packages);

    /// <summary>The repositories whose artifacts were read: those holding the most artifact storage on the bill first.</summary>
    public IReadOnlyList<ArtifactRepo> ArtifactRepos { get; }

    /// <summary>The live artifact name patterns of the repositories that count, ranked by what deleting them now spares.</summary>
    public IReadOnlyList<ArtifactTarget> Artifacts { get; }

    /// <summary>The repositories holding Packages storage this month, most first. Empty without the bill.</summary>
    public IReadOnlyList<PackageRepo> PackageRepos { get; }

    /// <summary>The repository the bill puts the most artifact storage on, and its share of it; null without the bill or with none.</summary>
    public (string Name, double Share)? TopArtifactRepo { get; }

    /// <summary>The repository the bill puts the most Packages storage on (packages linked to none set aside), and its share.</summary>
    public (string Name, double Share)? TopPackageRepo { get; }

    /// <summary>The artifacts read of <see cref="TopArtifactRepo"/>, when they were read.</summary>
    public ArtifactRepo? TopArtifactRepoRead { get; }

    /// <summary>
    /// The billed private package to look at first: the one with the most versions in <see cref="TopPackageRepo"/>, or,
    /// without it, the billed private package with the most versions. Null when the packages were not read or none is billed.
    /// </summary>
    public PackageFacts? TopPackage { get; }

    /// <summary>How many name patterns <see cref="Artifacts"/> keeps.</summary>
    public const int ArtifactTargets = 12;

    public UsageTargets(UsageReading reading)
    {
        var s = reading.Snapshot;
        var now = s.At.ToUniversalTime();
        var storage = reading.StorageByRepository;
        var bill = s.Billing is not null;

        RepoStorageOf? Row(string name) => storage.FirstOrDefault(r => PlanUsageService.RepoMatches(r.Repository, name)) is { } row
            ? new RepoStorageOf(row.ActionsGb, row.HeldActionsGb) : null;

        var repos = new List<ArtifactRepo>();
        if (s.Artifacts is { } mine)
        {
            var row = Row(s.Facts.FullName);
            repos.Add(new ArtifactRepo(s.Facts.FullName, true, s.Facts.Private || row is { ActionsGb: > 0 }, row?.ActionsGb, row?.HeldActionsGb, mine, s.Retention, null));
        }
        foreach (var other in s.AccountRepos.Where(x => x.Artifacts is not null))
        {
            var row = Row(other.FullName);
            // The bill named it for its artifact storage, so its artifacts count.
            repos.Add(new ArtifactRepo(other.FullName, false, true, row?.ActionsGb, row?.HeldActionsGb, other.Artifacts!, other.Retention, other.Note));
        }
        ArtifactRepos = repos.OrderByDescending(r => r.BillGb ?? -1).ThenByDescending(r => r.Artifacts.LiveBytes).ToList();

        var since = now.AddDays(-PlanUsageService.RecentDays);
        Artifacts = ArtifactRepos.Where(r => r.Counts)
            .SelectMany(r => r.Artifacts.Groups.Where(g => g.Live > 0)
                .Select(g => new ArtifactTarget(r.FullName, r.IsThis, g, g.NewestUpload is { } n && n < since)))
            .OrderByDescending(t => t.Group.ByteDaysLeft).ThenByDescending(t => t.Group.LiveBytes)
            .ThenBy(t => t.Repository, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Group.Pattern, StringComparer.Ordinal)
            .Take(ArtifactTargets).ToList();

        var artifactTotal = storage.Sum(r => r.ActionsGb);
        if (bill && artifactTotal > 0 && storage.Where(r => r.Repository is not null && r.ActionsGb > 0).MaxBy(r => r.ActionsGb) is { } topA)
            TopArtifactRepo = (FullName(topA.Repository!, s.Facts.Owner), topA.ActionsGb / artifactTotal);
        if (TopArtifactRepo is { } ta)
            TopArtifactRepoRead = ArtifactRepos.FirstOrDefault(r => r.FullName.Equals(ta.Name, StringComparison.OrdinalIgnoreCase));

        var packages = s.Packages?.Packages ?? [];
        var billed = packages.Where(p => p.Metered).ToList();
        var packageTotal = storage.Sum(r => r.PackagesGb);
        PackageRepos = !bill || packageTotal <= 0 ? [] : storage.Where(r => r.PackagesGb > 0)
            .OrderByDescending(r => r.PackagesGb).ThenBy(r => r.Repository ?? "~", StringComparer.OrdinalIgnoreCase)
            .Select(r => new PackageRepo(r.Repository, r.IsThis, r.PackagesGb, r.PackagesGb / packageTotal, r.HeldPackagesGb, r.StartPackagesGb,
                billed.Where(p => r.Repository is null ? p.Repository is null : p.Repository is { } pr && PlanUsageService.RepoMatches(r.Repository, pr))
                    .OrderByDescending(p => p.VersionCount).ThenBy(p => p.Name, StringComparer.Ordinal).ToList()))
            .ToList();
        var topP = PackageRepos.FirstOrDefault(r => r.Repository is not null);
        if (topP is not null) TopPackageRepo = (FullName(topP.Repository!, s.Facts.Owner), topP.Share);
        TopPackage = topP?.Packages.FirstOrDefault()
                     ?? billed.OrderByDescending(p => p.VersionCount).ThenBy(p => p.Name, StringComparer.Ordinal).FirstOrDefault();
    }

    private sealed record RepoStorageOf(double ActionsGb, double? HeldActionsGb);

    /// <summary>A repository as the bill names it, as <c>owner/repo</c>: GitHub writes some lines with the bare name.</summary>
    internal static string FullName(string name, string owner) => name.Contains('/') ? name : $"{owner}/{name}";

    /// <summary>Live bytes of the repositories that count, expiring on their own within 7 and 30 days, of all their live bytes.</summary>
    public (long Live, long In7Days, long In30Days, DateTimeOffset? Last) Expiry
    {
        get
        {
            var counted = ArtifactRepos.Where(r => r.Counts).Select(r => r.Artifacts).ToList();
            return (counted.Sum(a => a.LiveBytes), counted.Sum(a => a.ExpiringWithin7Days), counted.Sum(a => a.ExpiringWithin30Days), counted.Max(a => a.LastExpiry));
        }
    }

    /// <summary>The oldest active version read of a package, when its versions were read.</summary>
    public static DateTimeOffset? Oldest(PackageFacts p) => p.Versions?.Oldest;
}
