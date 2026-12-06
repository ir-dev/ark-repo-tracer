namespace ArkRepoTracer.Services;

/// <summary>
/// What each GitHub plan includes, as GitHub publishes it, and the limits that hold on every plan. The plan and usage
/// page takes every published figure from here and says on the page when they were checked. GitHub changes them from
/// time to time: to update, correct the table, move <see cref="Checked"/> to the day you read the sources, and keep the
/// sources list current. Nothing here is read from GitHub at run time; what an account has used is.
/// </summary>
public static class GitHubPlans
{
    /// <summary>The day every figure below was compared with the sources.</summary>
    public static readonly DateOnly Checked = new(2026, 12, 6);

    public static readonly IReadOnlyList<(string Title, string Url)> Sources =
    [
        ("GitHub Actions billing", "https://docs.github.com/en/billing/concepts/product-billing/github-actions"),
        ("GitHub Actions limits", "https://docs.github.com/en/actions/reference/limits"),
        ("GitHub Packages billing", "https://docs.github.com/en/billing/concepts/product-billing/github-packages"),
        ("Git LFS billing", "https://docs.github.com/en/billing/concepts/product-billing/git-lfs"),
        ("GitHub Codespaces billing", "https://docs.github.com/en/billing/concepts/product-billing/github-codespaces"),
        ("Large files on GitHub", "https://docs.github.com/en/repositories/working-with-files/managing-large-files/about-large-files-on-github"),
    ];

    /// <summary>One plan's included usage each month.</summary>
    /// <param name="IncludedComputeUsd">Actions compute on GitHub-hosted runners in private repositories. GitHub states it as money, not minutes.</param>
    /// <param name="SharedStorageMb">Actions artifacts and GitHub Packages share this storage. Kept in MB so it reads as GitHub writes it (500 MB, not 0.49 GB).</param>
    /// <param name="PackagesTransferGb">GitHub Packages data transfer out, per month.</param>
    /// <param name="CodespacesCoreHours">Personal accounts only: organizations have no free Codespaces quota.</param>
    public sealed record Plan(
        string Key, string Name, bool ForOrganizations,
        decimal IncludedComputeUsd, int SharedStorageMb, double PackagesTransferGb,
        double LfsStorageGib, double LfsBandwidthGib,
        double? CodespacesCoreHours, double? CodespacesStorageGbMonth,
        int ConcurrentJobs, int ConcurrentMacJobs)
    {
        /// <summary>The included compute as standard 2-core Linux minutes, the unit most people count in.</summary>
        public int LinuxMinutes => (int)Math.Round(IncludedComputeUsd / LinuxRate);

        public double SharedStorageGb => SharedStorageMb / 1024.0;
    }

    // The Actions billing page and the Actions limits page give GitHub Pro 1 GB of artifact storage; the Packages page
    // gives it 2 GB, and both say the storage is shared. The lower figure is used, so a warning is never late.
    public static readonly Plan Free = new("free", "GitHub Free", false, 12m, 500, 1, 10, 10, 120, 15, 20, 5);
    public static readonly Plan Pro = new("pro", "GitHub Pro", false, 18m, 1024, 10, 10, 10, 180, 20, 40, 5);
    public static readonly Plan FreeOrg = new("free-org", "GitHub Free for organizations", true, 12m, 500, 1, 10, 10, null, null, 20, 5);
    public static readonly Plan Team = new("team", "GitHub Team", true, 18m, 2048, 10, 250, 250, null, null, 60, 5);
    public static readonly Plan Enterprise = new("enterprise", "GitHub Enterprise Cloud", true, 300m, 50 * 1024, 100, 250, 250, null, null, 500, 50);

    /// <summary>The plans an account of this kind can be on, smallest first.</summary>
    public static IReadOnlyList<Plan> For(bool organization) => organization ? [FreeOrg, Team, Enterprise] : [Free, Pro];

    /// <summary>A plan by its <see cref="Plan.Key"/>, among those an account of this kind can be on. Null for any other key.</summary>
    public static Plan? FromKey(string? key, bool organization) =>
        For(organization).FirstOrDefault(p => p.Key.Equals(key?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The plan GitHub names in <c>plan.name</c> of <c>GET /user</c> or <c>GET /orgs/{org}</c>. Null for a name this
    /// table does not know, which the page then shows as GitHub wrote it, without figures.
    /// </summary>
    public static Plan? FromApiName(string? name, bool organization) => name?.Trim().ToLowerInvariant() switch
    {
        "free" => organization ? FreeOrg : Free,
        "pro" or "developer" when !organization => Pro,
        "team" or "business" when organization => Team,
        "enterprise" or "enterprise_cloud" or "business_plus" or "ghec" when organization => Enterprise,
        _ => null,
    };

    /// <summary>A GitHub-hosted runner, its billing SKU, and its price per minute.</summary>
    public sealed record Runner(string Sku, string Name, string Family, decimal PerMinuteUsd);

    public const decimal LinuxRate = 0.006m;

    public static readonly IReadOnlyList<Runner> Runners =
    [
        new("actions_linux_slim", "Linux 1-core", "Linux", 0.002m),
        new("actions_linux", "Linux 2-core", "Linux", LinuxRate),
        new("actions_linux_arm", "Linux 2-core arm64", "Linux", 0.005m),
        new("actions_windows", "Windows 2-core", "Windows", 0.010m),
        new("actions_windows_arm", "Windows 2-core arm64", "Windows", 0.010m),
        new("actions_macos", "macOS", "macOS", 0.062m),
    ];

    /// <summary>The runner family a billing SKU belongs to: Linux, Windows, macOS, or Other (larger runners and the rest).</summary>
    public static string Family(string sku)
    {
        var s = sku.ToLowerInvariant();
        return s.Contains("macos") || s.Contains("mac_") ? "macOS" : s.Contains("windows") ? "Windows" : s.Contains("linux") ? "Linux" : "Other";
    }

    // ---- limits on every plan ----

    /// <summary>Actions cache per repository. Past it GitHub evicts the least recently used caches; it bills for more only when the limit was raised.</summary>
    public const double CacheGbPerRepo = 10;
    public const int FileWarnMiB = 50, FileBlockMiB = 100, BrowserUploadMiB = 25;
    public const double RepoIdealGb = 1, RepoStrongGb = 5;
    public const int JobHours = 6, WorkflowRunDays = 35, MatrixJobs = 256, ReRuns = 50, WorkflowFileKb = 500;

    /// <summary>The limits that hold whatever the plan, for the table on the page: the limit, its value, and what it means.</summary>
    public static IReadOnlyList<(string Limit, string Value, string Means)> EveryPlan =>
    [
        ("A file in a push", $"{FileBlockMiB} MiB", $"GitHub refuses a push with a file over {FileBlockMiB} MiB, and warns above {FileWarnMiB} MiB. Bigger files belong in Git LFS."),
        ("A file added in the browser", $"{BrowserUploadMiB} MiB", "Uploads through the web page stop here."),
        ("Repository size", $"under {RepoIdealGb:0} GB, at most {RepoStrongGb:0} GB", $"GitHub's advice: ideally under {RepoIdealGb:0} GB, and under {RepoStrongGb:0} GB strongly recommended. Larger repositories are slow to clone for everyone."),
        ("Actions cache", $"{CacheGbPerRepo:0} GB per repository", "Past it, the least recently used caches are evicted. Nothing is billed unless the limit was raised."),
        ("One job", $"{JobHours} hours", "A job on a GitHub-hosted runner is stopped after this. Self-hosted runners allow 5 days."),
        ("One workflow run", $"{WorkflowRunDays} days", "Including time spent waiting and on approvals."),
        ("A job matrix", $"{MatrixJobs} jobs", "Per workflow run."),
        ("Re-runs", $"{ReRuns} per run", "A workflow run can be re-run this many times."),
        ("A workflow file", $"{WorkflowFileKb} KB", "Each file in .github/workflows."),
    ];
}
