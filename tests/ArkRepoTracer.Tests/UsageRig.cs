using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>Every line a logger was given, as it would be written: to check nothing names an account, a repository or a package.</summary>
internal sealed class ListLogger<T>(List<string> sink) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (sink) sink.Add($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : " " + exception)}");
    }
}

/// <summary>
/// A look at plan and usage against a scripted GitHub, on 5 December 2026 at noon (108 hours into a 744-hour month):
/// the personal account "acme", its private repository "acme/app", and whatever packages, artifacts and bill a test
/// gives it. Every log line any part of it writes is kept.
/// </summary>
internal sealed class UsageRig
{
    public TestClock Clock { get; } = new();
    public FakeGitHub GitHub { get; } = new();
    public List<string> Logs { get; } = [];
    public PlanUsageService Service { get; }

    public UsageRig(Action<FakeGitHub> routes, string? scopes = null)
    {
        routes(GitHub);
        if (scopes is not null) GitHub.Headers = r => r.Headers.Add("X-OAuth-Scopes", scopes);
        var gate = new HostGate(Clock, TimeSpan.Zero);
        var api = new ProviderClient(new HttpClient(GitHub), Options.Create(new GitHubOptions()), gate,
            new MemoryCache(new MemoryCacheOptions()), new ListLogger<ProviderClient>(Logs));
        Service = new PlanUsageService(api, gate, new ListLogger<PlanUsageService>(Logs));
    }

    public static RepoRef Repo(string path = "acme/app") => new RepoReferenceParser().Parse(path).Repo!;

    public async Task<UsageSnapshot> LookAsync(RepoCredential? credential, string? ownerKey = null)
    {
        var outcome = await Service.LookAsync(Repo(), credential, credential is null ? "none" : "token", default, ownerKey);
        Assert.Equal("ready", outcome.Status);
        return outcome.Snapshot!;
    }

    public IEnumerable<string> Paths => GitHub.Requests.Select(r => r.RequestUri!.PathAndQuery);

    // ---------- the account ----------

    public const string PrivateRepo = """{"full_name":"acme/app","private":true,"visibility":"private","size":2048,"owner":{"login":"acme","type":"User"},"default_branch":"main"}""";
    public const string PublicRepo = """{"full_name":"acme/app","private":false,"visibility":"public","size":2048,"owner":{"login":"acme","type":"User"},"default_branch":"main"}""";
    public const string Me = """{"login":"acme","plan":{"name":"pro","space":976562499,"private_repos":9999,"collaborators":0},"disk_usage":12345}""";
    public const string BillPath = "/users/acme/settings/billing/usage?year=2026&month=12";
    public const string ArtifactsPath = "/repos/acme/app/actions/artifacts?per_page=100&page=1";
    public const string RetentionPath = "/repos/acme/app/actions/permissions/artifact-and-log-retention";
    public const string Retention90 = """{"days":90,"maximum_allowed_days":400}""";
    public const string RunsPath = "/repos/acme/app/actions/runs?per_page=100&exclude_pull_requests=true&created=%3E%3D2026-12-01";

    public const string EmptyBill = """{"usageItems":[]}""";
    public const string NoArtifacts = """{"total_count":0,"artifacts":[]}""";
    public const string NoRuns = """{"total_count":0,"workflow_runs":[]}""";

    /// <summary>The repository, the plan, an empty bill, a small cache, no artifacts, the 90-day retention and no runs. A test changes what it needs.</summary>
    public static void Account(FakeGitHub g) => g
        .On("/repos/acme/app", PrivateRepo)
        .On("/user", Me)
        .On(BillPath, EmptyBill)
        .On("/repos/acme/app/actions/cache/usage", """{"full_name":"acme/app","active_caches_size_in_bytes":1048576,"active_caches_count":1}""")
        .On("/repos/acme/app/actions/cache/storage-limit", """{"max_cache_size_gb":10}""")
        .On(ArtifactsPath, NoArtifacts)
        .On(RetentionPath, Retention90)
        .On(RunsPath, NoRuns);

    public static string PackagesList(string account, string type) => $"{account}/packages?package_type={type}&per_page=100";

    /// <summary>No package in any registry, for the account path given.</summary>
    public static void NoPackages(FakeGitHub g, string account = "/users/acme")
    {
        foreach (var type in PlanUsageService.PackageTypes) g.On(PackagesList(account, type), "[]");
    }
}
