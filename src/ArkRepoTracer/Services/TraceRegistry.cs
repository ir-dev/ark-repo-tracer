using System.Collections.Concurrent;
using System.Security.Cryptography;
using Ark.Rapid;
using ArkRepoTracer.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>Who asked for a trace, as far as the request shows it: an address and a browser.</summary>
/// <param name="Ip">The client address, after the forwarded headers this host was told to trust.</param>
/// <param name="UserAgent">The browser's own description of itself, as sent.</param>
/// <param name="Device">A short reading of it: <c>desktop · macOS · Chrome</c>. A guess; the user agent is the record.</param>
public sealed record ClientInfo(string Ip, string UserAgent, string Device)
{
    public static ClientInfo Of(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        if (address is { IsIPv4MappedToIPv6: true }) address = address.MapToIPv4();
        var agent = TraceRegistry.Clean(http.Request.Headers.UserAgent.ToString(), 400);
        return new ClientInfo(address?.ToString() ?? "unknown", agent, Describe(agent));
    }

    /// <summary>Kind of device, operating system and browser, read from a user agent. Whatever cannot be told is left out.</summary>
    internal static string Describe(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "unknown";
        bool Has(params string[] marks) => marks.Any(m => userAgent.Contains(m, StringComparison.OrdinalIgnoreCase));

        var kind = Has("bot", "crawler", "spider", "slurp") ? "bot"
            : Has("curl/", "wget/", "python-", "httpclient", "postmanruntime", "go-http-client", "okhttp", "node-fetch", "axios/") ? "script"
            : Has("ipad", "tablet") || (Has("android") && !Has("mobile")) ? "tablet"
            : Has("mobi", "iphone", "ipod", "android") ? "phone"
            : "desktop";
        // An iPhone says "like Mac OS X" and Android says "Linux": the narrower name is looked for first.
        var os = Has("windows") ? "Windows"
            : Has("iphone", "ipad", "ipod") ? "iOS"
            : Has("android") ? "Android"
            : Has("mac os x", "macintosh") ? "macOS"
            : Has("cros") ? "ChromeOS"
            : Has("linux", "x11") ? "Linux"
            : "";
        // Nearly every browser also says "Chrome" and "Safari": those two are asked last.
        var browser = Has("edg/", "edga/", "edgios/") ? "Edge"
            : Has("opr/", "opera") ? "Opera"
            : Has("firefox/", "fxios/") ? "Firefox"
            : Has("chrome/", "crios/") ? "Chrome"
            : Has("safari/") ? "Safari"
            : "";
        return string.Join(" · ", new[] { kind, os, browser }.Where(part => part.Length > 0));
    }
}

/// <summary>
/// The host's own record, in one SQLite file beside the reports (written through Ark.Rapid.Database):
/// <code>
/// repos       one row per repository: its name, whether it is public or private, and two random keys. A
///             private repository's reports are filed under the first. Its badge is shown under the second,
///             so the badge can be put anywhere without giving anyone the way to the reports.
/// trace_log   one row per request for a trace: when, from which address and browser, and how it ended.
/// </code>
/// Nothing here is shown to visitors. A trace never waits on this record and never fails because of it: when
/// the file cannot be written, the failure is logged and the trace goes on.
/// </summary>
public sealed class TraceRegistry
{
    public const string FileName = "ark-repo-tracer.db";
    private const string Repos = "repos", Log = "trace_log";

    private static Dictionary<string, ColumnProp> RepoColumns => new()
    {
        ["repo_id"] = new ColumnProp { Seq = 0, DataType = typeof(string), Size = 32, Constraints = [Constraint.Primary, Constraint.NotNull] },
        ["repo_key"] = new ColumnProp { Seq = 10, DataType = typeof(string), Size = 600, Constraints = [Constraint.Unique, Constraint.NotNull] },
        ["provider"] = new ColumnProp { Seq = 20, DataType = typeof(string), Size = 100 },
        ["repo_host"] = new ColumnProp { Seq = 30, DataType = typeof(string), Size = 255 },
        ["repo_name"] = new ColumnProp { Seq = 40, DataType = typeof(string), Size = 600 },
        ["visibility"] = new ColumnProp { Seq = 50, DataType = typeof(string), Size = 10, Constraints = [Constraint.NotNull] },
        ["first_seen_utc"] = new ColumnProp { Seq = 60, DataType = typeof(DateTime) },
        ["last_seen_utc"] = new ColumnProp { Seq = 70, DataType = typeof(DateTime) },
        ["badge_id"] = BadgeColumn,
    };

    // On its own as well: a file made before badges had their own key gets the column added.
    private static ColumnProp BadgeColumn => new() { Seq = 80, DataType = typeof(string), Size = 32 };

    /// <summary>A row of <c>repos</c>, as far as the keys need it.</summary>
    private sealed class RepoRow
    {
        public string? RepoId { get; set; }
        public string? BadgeId { get; set; }
        public string? RepoKey { get; set; }
        public string? Visibility { get; set; }

        /// <summary>Where the repository's reports and badge are filed in the <see cref="ReportStore"/>.</summary>
        public string? Filed => !ReportStore.IsValidId(RepoId) ? null
            : Visibility == "private" ? ReportAddress.PrivateKey(RepoId!)
            : ReportAddress.IsRepoKey(RepoKey) ? RepoKey : null;
    }

    private const string RowColumns = "repo_id AS RepoId, badge_id AS BadgeId, repo_key AS RepoKey, visibility AS Visibility";

    private static Dictionary<string, ColumnProp> LogColumns => new()
    {
        ["id"] = new ColumnProp { Seq = 0, DataType = typeof(long), Constraints = [Constraint.Primary_AutoIncrement, Constraint.NotNull] },
        ["requested_utc"] = new ColumnProp { Seq = 10, DataType = typeof(DateTime), Constraints = [Constraint.NotNull] },
        ["outcome"] = new ColumnProp { Seq = 20, DataType = typeof(string), Size = 20, Constraints = [Constraint.NotNull] },
        ["client_ip"] = new ColumnProp { Seq = 30, DataType = typeof(string), Size = 64 },
        ["device"] = new ColumnProp { Seq = 40, DataType = typeof(string), Size = 100 },
        ["user_agent"] = new ColumnProp { Seq = 50, DataType = typeof(string), Size = 400 },
        ["repo_id"] = new ColumnProp { Seq = 60, DataType = typeof(string), Size = 32 },
        ["repo_key"] = new ColumnProp { Seq = 70, DataType = typeof(string), Size = 600 },
        ["provider"] = new ColumnProp { Seq = 80, DataType = typeof(string), Size = 100 },
        ["visibility"] = new ColumnProp { Seq = 90, DataType = typeof(string), Size = 10 },
        ["access_mode"] = new ColumnProp { Seq = 100, DataType = typeof(string), Size = 20 },
        ["trace_id"] = new ColumnProp { Seq = 110, DataType = typeof(string), Size = 32 },
        ["finished_utc"] = new ColumnProp { Seq = 120, DataType = typeof(DateTime) },
        ["duration_seconds"] = new ColumnProp { Seq = 130, DataType = typeof(double) },
        ["grade"] = new ColumnProp { Seq = 140, DataType = typeof(string), Size = 4 },
        ["score"] = new ColumnProp { Seq = 150, DataType = typeof(int) },
        ["report"] = new ColumnProp { Seq = 160, DataType = typeof(string), Size = 700 },
        ["note"] = new ColumnProp { Seq = 170, DataType = typeof(string), Size = 400 },
    };

    private readonly ArkDbManager _db;
    private readonly ILogger<TraceRegistry> _log;
    private readonly Lazy<Task<bool>> _ready;
    private readonly SemaphoreSlim _write = new(1, 1);

    // Badge key → where that repository is filed. A badge image is asked for far more often than anything else
    // here, so a key that has been looked up once is not looked up again. Every change of a row passes through
    // this class, which keeps the two in step.
    private readonly ConcurrentDictionary<string, string> _badges = new(StringComparer.Ordinal);

    public TraceRegistry(IOptions<TracerOptions> options, IWebHostEnvironment env, ILogger<TraceRegistry> log)
        : this(Path.Combine(options.Value.DataRoot(env.ContentRootPath), FileName), log) { }

    internal TraceRegistry(string file, ILogger<TraceRegistry> log)
    {
        DatabaseFile = Path.GetFullPath(file);
        _log = log;
        _db = new SqliteManager(new SqliteConnectionStringBuilder { DataSource = DatabaseFile }.ToString());
        _ready = new Lazy<Task<bool>>(OpenAsync);
    }

    /// <summary>Where the record is kept.</summary>
    public string DatabaseFile { get; }

    /// <summary>Creates the file and its tables when they are not there yet. False when the record cannot be kept.</summary>
    public Task<bool> ReadyAsync() => _ready.Value;

    private async Task<bool> OpenAsync()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DatabaseFile)!);
            await _db.CreateTableAsync(Repos, RepoColumns);
            await _db.CreateTableAsync(Log, LogColumns);
            await _db.AddColumnAsync(Repos, "badge_id", BadgeColumn);
            await _db.ExecuteAsync($"CREATE UNIQUE INDEX IF NOT EXISTS ux_{Repos}_badge ON {Repos} (badge_id);");
            await _db.ExecuteAsync($"CREATE INDEX IF NOT EXISTS ix_{Log}_requested ON {Log} (requested_utc);");
            await _db.ExecuteAsync($"CREATE INDEX IF NOT EXISTS ix_{Log}_trace ON {Log} (trace_id);");
            // A trace that was still waiting or running when the host last stopped never came to an end.
            await _db.ExecuteAsync($"UPDATE {Log} SET outcome = 'interrupted' WHERE outcome = 'queued';");
            return true;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The trace record at {File} could not be opened. Traces go on, but none is recorded, and a private repository gets a new badge address with every trace", DatabaseFile);
            return false;
        }
    }

    /// <summary>
    /// The key a repository is known by: 128 random bits, made the first time the repository is seen and the
    /// same ever after. Whether it is public or private is noted each time, so a change of visibility shows.
    /// Null when the record cannot be read or written.
    /// </summary>
    public async Task<string?> RepoIdAsync(RepoRef repo, bool isPrivate)
    {
        if (!await ReadyAsync()) return null;
        var key = ReportAddress.RepoKey(repo);
        var now = DateTime.UtcNow;
        var visibility = isPrivate ? "private" : "public";
        await _write.WaitAsync();
        try
        {
            var known = (await _db.ExecuteSelectAsync<RepoRow>($"SELECT {RowColumns} FROM {Repos} WHERE repo_key = {await _db.GetSqlValueAsync(key)};")).FirstOrDefault();
            if (known is not null)
            {
                if (!ReportStore.IsValidId(known.RepoId)) return null;
                // A row from before badges had a key of their own is given one here.
                var badge = ReportStore.IsValidId(known.BadgeId) ? known.BadgeId! : NewKey();
                await _db.UpdateTableAsync(Repos,
                    new Dictionary<string, object> { ["visibility"] = visibility, ["last_seen_utc"] = now, ["badge_id"] = badge },
                    new Dictionary<string, object> { ["repo_id"] = known.RepoId! });
                Remember(badge, new RepoRow { RepoId = known.RepoId, RepoKey = key, Visibility = visibility });
                return known.RepoId;
            }

            var row = new RepoRow { RepoId = NewKey(), BadgeId = NewKey(), RepoKey = key, Visibility = visibility };
            await _db.InsertTableAsync(Repos, new Dictionary<string, object>
            {
                ["repo_id"] = row.RepoId,
                ["repo_key"] = key,
                ["provider"] = Clean(repo.ProviderName, 100),
                ["repo_host"] = Clean(repo.Host, 255),
                ["repo_name"] = Clean(repo.DisplayName, 600),
                ["visibility"] = visibility,
                ["first_seen_utc"] = now,
                ["last_seen_utc"] = now,
                ["badge_id"] = row.BadgeId,
            });
            Remember(row.BadgeId, row);
            return row.RepoId;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The key of a repository could not be read from the trace record: {Error}", ex.Message);
            return null;
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>
    /// The key a repository's badge is shown under: a second 128 random bits, with no way from it to the first.
    /// Whoever is shown the badge learns the grade and nothing else: not the repository, and not the address
    /// of its reports. Null when the repository is not in the record.
    /// </summary>
    /// <param name="repoId">The repository's own key, as <see cref="RepoIdAsync"/> gave it.</param>
    public async Task<string?> BadgeIdAsync(string? repoId)
    {
        if (!ReportStore.IsValidId(repoId) || !await ReadyAsync()) return null;
        await _write.WaitAsync();
        try
        {
            var row = (await _db.ExecuteSelectAsync<RepoRow>($"SELECT {RowColumns} FROM {Repos} WHERE repo_id = {await _db.GetSqlValueAsync(repoId!)};")).FirstOrDefault();
            if (row is null) return null;
            if (!ReportStore.IsValidId(row.BadgeId))
            {
                row.BadgeId = NewKey();
                await _db.UpdateTableAsync(Repos,
                    new Dictionary<string, object> { ["badge_id"] = row.BadgeId },
                    new Dictionary<string, object> { ["repo_id"] = repoId! });
            }
            Remember(row.BadgeId!, row);
            return row.BadgeId;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The badge key of a repository could not be read from the trace record: {Error}", ex.Message);
            return null;
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>
    /// Where the repository behind a badge key is filed in the <see cref="ReportStore"/>: under its private key
    /// while it is private, under its name once it is public. Null for a key nobody was given.
    /// </summary>
    public async Task<string?> BadgeTargetAsync(string? badgeId)
    {
        if (!ReportStore.IsValidId(badgeId)) return null;
        if (_badges.TryGetValue(badgeId!, out var filed)) return filed;
        if (!await ReadyAsync()) return null;
        try
        {
            var row = (await _db.ExecuteSelectAsync<RepoRow>($"SELECT {RowColumns} FROM {Repos} WHERE badge_id = {await _db.GetSqlValueAsync(badgeId!)};")).FirstOrDefault();
            if (row is null) return null;
            Remember(badgeId!, row);
            return row.Filed;
        }
        catch (Exception ex)
        {
            _log.LogWarning("A badge key could not be looked up in the trace record: {Error}", ex.Message);
            return null;
        }
    }

    private void Remember(string badgeId, RepoRow row)
    {
        if (row.Filed is { } filed) _badges[badgeId] = filed;
        else _badges.TryRemove(badgeId, out _);
    }

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Writes down one request for a trace.</summary>
    /// <param name="outcome">
    /// <c>queued</c> (a trace was started; <see cref="FinishAsync"/> later says how it ended), <c>joined</c> (the
    /// repository was already being traced), <c>reused</c> (nothing had changed, so the last report was given
    /// again) or <c>refused</c> (the visitor's hourly budget or the queue was full).
    /// </param>
    public async Task RecordAsync(RepoRef repo, string? repoId, bool isPrivate, string accessMode, ClientInfo client, string outcome,
        string? traceId = null, ReportCard? report = null, string? note = null)
    {
        if (!await ReadyAsync()) return;
        await _write.WaitAsync();
        try
        {
            await _db.InsertTableAsync(Log, new Dictionary<string, object?>
            {
                ["requested_utc"] = DateTime.UtcNow,
                ["outcome"] = outcome,
                ["client_ip"] = Clean(client.Ip, 64),
                ["device"] = Clean(client.Device, 100),
                ["user_agent"] = Clean(client.UserAgent, 400),
                ["repo_id"] = repoId,
                ["repo_key"] = ReportAddress.RepoKey(repo),
                ["provider"] = Clean(repo.ProviderName, 100),
                ["visibility"] = isPrivate ? "private" : "public",
                ["access_mode"] = Clean(accessMode, 20),
                ["trace_id"] = traceId,
                ["grade"] = report?.Grade,
                ["score"] = report?.Overall,
                ["report"] = report?.Folder,
                ["note"] = note is null ? null : Clean(note, 400),
            }!);
        }
        catch (Exception ex)
        {
            _log.LogWarning("A trace request could not be written to the trace record: {Error}", ex.Message);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>Completes the row of a trace that was started: how it ended, how long it took, and the report it left.</summary>
    /// <param name="refusedBecause">Set when the trace never ran because the host would not take it.</param>
    public async Task FinishAsync(TraceJob job, string? refusedBecause = null)
    {
        if (!await ReadyAsync()) return;
        var finished = job.FinishedAt ?? DateTimeOffset.UtcNow;
        await _write.WaitAsync();
        try
        {
            await _db.UpdateTableAsync(Log,
                new Dictionary<string, object?>
                {
                    ["outcome"] = refusedBecause is not null ? "refused" : job.State switch { TraceState.Done => "done", TraceState.Cancelled => "cancelled", _ => "failed" },
                    ["finished_utc"] = finished.UtcDateTime,
                    ["duration_seconds"] = job.StartedAt is { } started ? Math.Round((finished - started).TotalSeconds, 1) : null,
                    ["grade"] = job.Report?.Grade,
                    ["score"] = job.Report?.Overall,
                    ["report"] = job.Report?.Folder,
                    ["note"] = (refusedBecause ?? job.Error) is { } why ? Clean(why, 400) : null,
                }!,
                // Only the request that started the trace: the rows of visitors who joined it stay as they are.
                new Dictionary<string, object> { ["trace_id"] = job.Id, ["outcome"] = "queued" });
        }
        catch (Exception ex)
        {
            _log.LogWarning("The end of trace {Id} could not be written to the trace record: {Error}", job.Id, ex.Message);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>One line of text, of a bounded length, with nothing in it that is not printable.</summary>
    internal static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var kept = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return kept.Length <= max ? kept : kept[..max];
    }
}
