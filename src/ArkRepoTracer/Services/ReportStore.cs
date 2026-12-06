using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>The few facts about a report that listings and the badge need, without loading the whole thing.</summary>
public sealed record ReportCard(string RepoKey, string Stamp, string Name, string Provider, bool IsPrivate, string Grade, int Overall, int Commits, int People, DateTimeOffset GeneratedAt)
{
    /// <summary>The repository's own page, when it has one on the web. Used to offer a fresh trace once the report is gone.</summary>
    public string? WebUrl { get; init; }

    /// <summary>The fingerprint of the branches and tags the report was made from.</summary>
    public string? Refs { get; init; }

    public string? Engine { get; init; }

    /// <summary>The ARK score rule book that scored the report (see ScoreRuleBook). 0: a report from before it had versions.</summary>
    public int Rules { get; init; }

    /// <summary>Checks the report could not measure: they moved nothing, and the dimension's weight shrank with them.</summary>
    public int Unmeasured { get; init; }

    [JsonIgnore] public string Folder => ReportAddress.Folder(RepoKey, Stamp);

    public static ReportCard Of(TraceReport report) => new(report.RepoKey, report.Stamp, report.Repo.Name, report.Repo.Provider, report.Repo.IsPrivate,
        report.Score.Grade, report.Score.Overall, report.Overview.Commits, report.Overview.Contributors, report.GeneratedAt)
    {
        WebUrl = report.Repo.WebUrl.StartsWith("https://", StringComparison.Ordinal) ? report.Repo.WebUrl : null,
        Refs = report.Refs,
        Engine = report.EngineVersion,
        Rules = report.Score.RuleBook,
        Unmeasured = report.Score.Unmeasured.Count,
    };
}

/// <summary>
/// Finished reports, under the data folder, laid out exactly as they are addressed:
/// <code>
/// github/owner/repo/
///     badge.json                         the newest grade
///     report/20261205-143015-12345/
///         report.json                    the report (report.html, .md and the fix plan are drawn from it)
///         card.json                      its summary, and who may delete it
/// </code>
/// Reports of repositories that needed a credential sit under <c>private/{128 random bits}</c> instead, the
/// key the <see cref="TraceRegistry"/> keeps for that repository, and are never listed.
/// <para>
/// The newest report of a repository is never removed for its age: it is the evidence for the badge.
/// </para>
/// </summary>
public sealed partial class ReportStore
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string ReportFile = "report.json", CardFile = "card.json", BadgeFile = "badge.json";

    /// <summary>What card.json holds. The trace id and the owner's proof never leave this class.</summary>
    private sealed record Entry(ReportCard Card, string? TraceId = null, string? OwnerHash = null);

    private readonly string _root;
    private readonly TracerOptions _options;
    private readonly ILogger<ReportStore> _log;
    private readonly ConcurrentDictionary<string, Entry> _reports = new(StringComparer.Ordinal);       // by folder
    private readonly ConcurrentDictionary<string, ReportCard> _badges = new(StringComparer.Ordinal);   // by repository key
    private readonly ConcurrentDictionary<string, string> _traces = new(StringComparer.Ordinal);       // trace id → folder
    private readonly Lock _write = new();

    public int RetainDays { get; }

    public ReportStore(IOptions<TracerOptions> options, IWebHostEnvironment env, IConfiguration config, ILogger<ReportStore> log)
        : this(Path.Combine(options.Value.DataRoot(env.ContentRootPath), "reports"),
            options.Value, config.GetValue("Tracer:RetainReportsDays", 30), log) { }

    internal ReportStore(string root, TracerOptions options, int retainDays, ILogger<ReportStore> log)
    {
        _root = Path.GetFullPath(root);
        _options = options;
        _log = log;
        RetainDays = retainDays;
        Directory.CreateDirectory(_root);
        LoadIndex();
        ImportFlatFiles();
    }

    /// <summary>A trace id, a device-flow handle, a private key: 128 random bits in lower-case hex.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    // ---------- paths ----------

    private string RepoDir(string repoKey) =>
        ReportAddress.IsRepoKey(repoKey) ? Path.Combine([_root, .. repoKey.Split('/')]) : throw new ArgumentException("Not a repository key.");

    private string ReportDir(string repoKey, string stamp) =>
        ReportAddress.IsStamp(stamp) ? Path.Combine(RepoDir(repoKey), "report", stamp) : throw new ArgumentException("Not a report stamp.");

    // ---------- writing ----------

    /// <summary>
    /// Files a report under its repository and the moment it was made, and moves the repository's badge to it.
    /// </summary>
    /// <param name="traceId">The id the trace was watched under, so that its link keeps leading to the report.</param>
    /// <param name="ownerKey">A secret only the visitor who started the trace holds. Only its hash is kept.</param>
    public async Task<ReportCard> SaveAsync(TraceReport report, string? traceId = null, string? ownerKey = null)
    {
        if (!ReportAddress.IsRepoKey(report.RepoKey)) throw new ArgumentException("The report has no valid repository key.");
        var at = ReportAddress.Truncate(report.GeneratedAt == default ? DateTimeOffset.UtcNow : report.GeneratedAt);
        string dir;
        lock (_write)
        {
            // Two traces of one repository finishing inside the same 10 microseconds: the later one takes the next step.
            while (Directory.Exists(dir = ReportDir(report.RepoKey, ReportAddress.Stamp(at)))) at = at.AddTicks(ReportAddress.StampTicks);
            Directory.CreateDirectory(dir);
        }
        report.GeneratedAt = at;
        report.Stamp = ReportAddress.Stamp(at);
        var entry = new Entry(ReportCard.Of(report), IsValidId(traceId) ? traceId : null, string.IsNullOrEmpty(ownerKey) ? null : Hash(ownerKey));

        try
        {
            var temp = Path.Combine(dir, "report.tmp");
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, report, Json);
            File.Move(temp, Path.Combine(dir, ReportFile), overwrite: true);
            // The card is written last: a folder without one is an interrupted save, and is cleared at the next start.
            await File.WriteAllTextAsync(Path.Combine(dir, CardFile), JsonSerializer.Serialize(entry, Json));
        }
        catch
        {
            RemoveDir(dir);
            throw;
        }

        _reports[entry.Card.Folder] = entry;
        if (entry.TraceId is not null) _traces[entry.TraceId] = entry.Card.Folder;
        lock (_write)
        {
            if (_badges.GetValueOrDefault(report.RepoKey) is not { } shown || string.CompareOrdinal(entry.Card.Stamp, shown.Stamp) >= 0)
                WriteBadge(entry.Card);
        }
        return entry.Card;
    }

    private void WriteBadge(ReportCard card)
    {
        var file = Path.Combine(RepoDir(card.RepoKey), BadgeFile);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(card, Json));
        File.Move(file + ".tmp", file, overwrite: true);
        _badges[card.RepoKey] = card;
    }

    // ---------- reading ----------

    public async Task<TraceReport?> GetAsync(string repoKey, string stamp)
    {
        if (!_reports.ContainsKey(ReportAddress.Folder(repoKey, stamp))) return null;
        var path = Path.Combine(ReportDir(repoKey, stamp), ReportFile);
        try
        {
            await using var stream = File.OpenRead(path);
            var report = await JsonSerializer.DeserializeAsync<TraceReport>(stream, Json);
            if (report is null) return null;
            // Where a report is filed is decided by its folder, never by what the file says about itself.
            report.RepoKey = repoKey;
            report.Stamp = stamp;
            return report;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _log.LogWarning("Report {Folder} could not be read: {Error}", ReportAddress.Folder(repoKey, stamp), ex.Message);
            return null;
        }
    }

    public ReportCard? Card(string repoKey, string stamp) => _reports.GetValueOrDefault(ReportAddress.Folder(repoKey, stamp))?.Card;

    /// <summary>The newest report of a repository that is still here.</summary>
    public ReportCard? Latest(string repoKey) =>
        _reports.Values.Where(e => e.Card.RepoKey == repoKey).Select(e => e.Card).MaxBy(c => c.Stamp, StringComparer.Ordinal);

    /// <summary>What the repository's badge shows: the grade of its newest report.</summary>
    public ReportCard? Badge(string repoKey) => _badges.GetValueOrDefault(repoKey);

    /// <summary>The report a finished trace was filed as, long after the trace itself has been forgotten.</summary>
    public string? FolderOfTrace(string? traceId) => IsValidId(traceId) ? _traces.GetValueOrDefault(traceId!) : null;

    /// <summary>
    /// A report of this repository made from exactly these branches and tags by this engine, and not long ago.
    /// Tracing again would clone the same history to say the same thing.
    /// </summary>
    /// <param name="rules">The ARK score rule book now in force: a report scored under another is traced again, not
    /// handed back, so no visitor is given a grade the current rules would not give.</param>
    public ReportCard? FindUnchanged(string repoKey, string? refs, string engine, int rules, TimeSpan within)
    {
        if (string.IsNullOrEmpty(refs) || within <= TimeSpan.Zero || ReportAddress.IsPrivateKey(repoKey)) return null;
        var since = DateTimeOffset.UtcNow - within;
        return _reports.Values.Select(e => e.Card)
            .Where(c => c.RepoKey == repoKey && c.Refs == refs && c.Engine == engine && c.Rules == rules && c.GeneratedAt > since)
            // The report that measured the most, then the newest: one that missed a check (GitHub did not answer for
            // the CI runs, say) is not handed out while a fuller one of the same refs is at hand.
            .OrderBy(c => c.Unmeasured).ThenByDescending(c => c.Stamp, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Whether the holder of these keys may delete the report. A report under a private key is its own
    /// capability: whoever has the link may. A report filed by name can be opened by anyone, so only the visitor
    /// who started its trace may.
    /// </summary>
    public bool MayDelete(string repoKey, string stamp, IEnumerable<string> ownerKeys)
    {
        if (_reports.GetValueOrDefault(ReportAddress.Folder(repoKey, stamp)) is not { } entry) return false;
        if (ReportAddress.IsPrivateKey(repoKey)) return true;
        return entry.OwnerHash is not null && ownerKeys.Any(k => Hash(k) == entry.OwnerHash);
    }

    /// <summary>The newest report of each public repository. Private ones are never returned.</summary>
    public List<ReportCard> RecentPublic(int count) =>
        !_options.ListPublicReports ? [] : _reports.Values.Select(e => e.Card)
            .Where(c => !c.IsPrivate && !ReportAddress.IsPrivateKey(c.RepoKey))
            .GroupBy(c => c.RepoKey).Select(g => g.MaxBy(c => c.Stamp, StringComparer.Ordinal)!)
            .OrderByDescending(c => c.GeneratedAt).Take(count).ToList();

    // ---------- removing ----------

    /// <summary>
    /// Removes one report at its owner's request. The badge moves back to the newest report that is left, and
    /// goes with the last one.
    /// </summary>
    public bool Delete(string repoKey, string stamp) => Remove(repoKey, stamp, keepBadge: false);

    /// <summary>
    /// Removes reports past their retention, except the newest report of each repository. That one is what the
    /// repository's badge was made from, so it stays for as long as the badge does: whoever follows a badge
    /// finds the report behind the grade. It goes when a newer trace replaces it and it has aged out, or when
    /// it is deleted by hand.
    /// </summary>
    public int PurgeExpired()
    {
        if (RetainDays <= 0) return 0;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetainDays);
        var n = 0;
        foreach (var reports in _reports.Values.Select(e => e.Card).GroupBy(c => c.RepoKey).ToList())
        {
            var evidence = reports.MaxBy(c => c.Stamp, StringComparer.Ordinal)!.Stamp;
            foreach (var card in reports.Where(c => c.GeneratedAt < cutoff && c.Stamp != evidence))
                if (Remove(card.RepoKey, card.Stamp, keepBadge: true)) n++;
        }
        return n;
    }

    private bool Remove(string repoKey, string stamp, bool keepBadge)
    {
        if (!ReportAddress.IsRepoKey(repoKey) || !ReportAddress.IsStamp(stamp)) return false;
        if (!_reports.TryRemove(ReportAddress.Folder(repoKey, stamp), out var entry)) return false;
        if (entry.TraceId is not null) _traces.TryRemove(entry.TraceId, out _);
        var dir = ReportDir(repoKey, stamp);
        RemoveDir(dir);

        lock (_write)
        {
            if (!keepBadge && _badges.GetValueOrDefault(repoKey) is { } shown && shown.Stamp == stamp)
            {
                if (Latest(repoKey) is { } next) WriteBadge(next);
                else
                {
                    _badges.TryRemove(repoKey, out _);
                    try { File.Delete(Path.Combine(RepoDir(repoKey), BadgeFile)); } catch (IOException) { }
                }
            }
            PruneEmpty(Path.GetDirectoryName(dir)!);
        }
        return true;
    }

    private void RemoveDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not remove {Dir}: {Error}", Path.GetRelativePath(_root, dir), ex.Message);
        }
    }

    /// <summary>Removes folders a deletion left empty, from the given one up to (never including) the data folder.</summary>
    private void PruneEmpty(string dir)
    {
        try
        {
            while (dir.Length > _root.Length && dir.StartsWith(_root, StringComparison.Ordinal) &&
                   Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir)!;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---------- start-up ----------

    private void LoadIndex()
    {
        foreach (var file in Directory.EnumerateFiles(_root, CardFile, SearchOption.AllDirectories))
        {
            var dir = Path.GetDirectoryName(file)!;
            var parts = Path.GetRelativePath(_root, dir).Split(Path.DirectorySeparatorChar);
            if (parts.Length < 4 || parts[^2] != "report") continue;
            var (repoKey, stamp) = (string.Join('/', parts[..^2]), parts[^1]);
            if (!ReportAddress.IsRepoKey(repoKey) || !ReportAddress.IsStamp(stamp) || !File.Exists(Path.Combine(dir, ReportFile))) continue;
            if (Read<Entry>(file) is not { Card: not null } entry) continue;
            // The folder says where a report is filed; the file is only believed for the rest.
            entry = entry with { Card = entry.Card with { RepoKey = repoKey, Stamp = stamp }, TraceId = IsValidId(entry.TraceId) ? entry.TraceId : null };
            _reports[entry.Card.Folder] = entry;
            if (entry.TraceId is not null) _traces[entry.TraceId] = entry.Card.Folder;
        }

        foreach (var file in Directory.EnumerateFiles(_root, BadgeFile, SearchOption.AllDirectories))
        {
            var repoKey = string.Join('/', Path.GetRelativePath(_root, Path.GetDirectoryName(file)!).Split(Path.DirectorySeparatorChar));
            if (ReportAddress.IsRepoKey(repoKey) && Read<ReportCard>(file) is { } card) _badges[repoKey] = card with { RepoKey = repoKey };
        }

        // A save that was cut short leaves a report folder without its card: nothing points at it, so it goes.
        foreach (var reports in Directory.EnumerateDirectories(_root, "report", SearchOption.AllDirectories).ToList())
            foreach (var dir in Directory.EnumerateDirectories(reports).Where(d => ReportAddress.IsStamp(Path.GetFileName(d)) && !File.Exists(Path.Combine(d, CardFile))).ToList())
                RemoveDir(dir);
    }

    private T? Read<T>(string file) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json); }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    /// <summary>
    /// Reports from before the folders: one <c>{id}.json</c> each, straight in the data folder. Each is filed
    /// where it belongs now. Its old id stays its trace id, so <c>/trace/{id}</c> still opens it.
    /// </summary>
    private void ImportFlatFiles()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*.json").ToList())
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!IsValidId(id)) continue;
            try
            {
                if (Read<TraceReport>(file) is not { } report) continue;
                report.RepoKey = report.Access.Mode == "public" && !report.Repo.IsPrivate
                    ? ReportAddress.RepoKey(report.Repo.Provider, report.Repo.Host, report.Repo.Name)
                    : ReportAddress.PrivateKey(id);
                SaveAsync(report, id).GetAwaiter().GetResult();
                File.Delete(file);
                File.Delete(Path.ChangeExtension(file, ".card"));
                _log.LogInformation("Moved report {Id} to {Folder}", id, ReportAddress.Folder(report.RepoKey, report.Stamp));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _log.LogWarning("Report {Id} could not be moved to its folder: {Error}", id, ex.Message);
            }
        }
    }

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    [GeneratedRegex("^[a-f0-9]{32}$")] private static partial Regex IdPattern();
}
