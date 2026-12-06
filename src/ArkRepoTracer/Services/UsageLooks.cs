using Microsoft.Extensions.Caching.Memory;

namespace ArkRepoTracer.Services;

/// <summary>
/// Looks at plan and usage, kept in this host's memory for a short while, each for the one browser that asked.
/// A look holds what GitHub answered and never the credential that asked. Nothing of it is written to disk: not with
/// a report, not in a log, not in the host's record.
/// <para>
/// A look is found two ways: by its own id, for its page, and as the newest look a browser holds for a repository,
/// for that repository's report page. Both need the key the browser was given with the look.
/// </para>
/// <para>
/// A look is kept for <see cref="Keep"/> after it is read. One taken beside a trace is kept for <see cref="Keep"/>
/// after the report is ready as well (<see cref="Touch"/>), so a long trace does not outlive its own look, but never
/// longer than <see cref="MaxKeep"/> after GitHub was asked.
/// </para>
/// </summary>
public sealed class UsageLooks(IMemoryCache cache, TimeProvider? time = null)
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);

    /// <summary>The longest a look is ever kept, counted from the moment GitHub was asked.</summary>
    public static readonly TimeSpan MaxKeep = TimeSpan.FromMinutes(60);

    /// <summary>The looks one key opens, newest first. A key normally opens one look; a few are kept in case.</summary>
    private const int PerKey = 4;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _index = new();

    /// <param name="Cap">The latest it may ever be kept: <see cref="MaxKeep"/> after it was put here, moments after GitHub
    /// answered. Counted on this class's own clock, like every expiry here.</param>
    private sealed record Held(UsageSnapshot Look, DateTimeOffset Until, DateTimeOffset Cap);

    public void Put(UsageSnapshot look)
    {
        var now = _time.GetUtcNow();
        var until = now + Keep;
        cache.Set("look:" + look.Id, new Held(look, until, now + MaxKeep), until);
        lock (_index)
        {
            var ids = cache.TryGetValue("looks-of:" + look.OwnerKey, out List<string>? seen) && seen is not null ? [.. seen] : new List<string>();
            ids.Remove(look.Id);
            ids.Insert(0, look.Id);
            cache.Set("looks-of:" + look.OwnerKey, ids.Take(PerKey).ToList(), now + MaxKeep);
        }
    }

    /// <summary>
    /// The report this look was taken beside is ready: the look is kept for <see cref="Keep"/> from now, so the browser
    /// that started a long trace still finds it there, and never past <see cref="MaxKeep"/> after it was read.
    /// </summary>
    public void Touch(string? id)
    {
        if (!ReportStore.IsValidId(id) || !cache.TryGetValue("look:" + id, out Held? held) || held is null) return;
        var until = Min(_time.GetUtcNow() + Keep, held.Cap);
        if (until <= held.Until) return;
        cache.Set("look:" + id, held with { Until = until }, until);
    }

    /// <summary>When the look will be forgotten, or null when it already has been.</summary>
    public DateTimeOffset? Until(string? id) =>
        ReportStore.IsValidId(id) && cache.TryGetValue("look:" + id, out Held? held) && held is not null ? held.Until : null;

    /// <summary>Forgets a look now, at the asking of the browser that holds its key (a shared computer).</summary>
    public bool Forget(string? id, IReadOnlyCollection<string> ownerKeys)
    {
        if (Get(id, ownerKeys) is null) return false;
        cache.Remove("look:" + id);
        return true;
    }

    /// <summary>The look, if it is still kept and this browser holds the key it was given with it.</summary>
    public UsageSnapshot? Get(string? id, IReadOnlyCollection<string> ownerKeys) =>
        ReportStore.IsValidId(id) && cache.TryGetValue("look:" + id, out Held? held) && held is not null && ownerKeys.Contains(held.Look.OwnerKey)
            ? held.Look : null;

    /// <summary>
    /// The newest look this browser holds for a GitHub repository, by its <c>owner/repo</c> name, letter case aside.
    /// A report page shows it beside the report. Another browser, holding none of the keys, finds nothing.
    /// </summary>
    public UsageSnapshot? Newest(string fullName, IReadOnlyCollection<string> ownerKeys)
    {
        UsageSnapshot? best = null;
        foreach (var key in ownerKeys)
        {
            if (!ReportStore.IsValidId(key) || !cache.TryGetValue("looks-of:" + key, out List<string>? ids) || ids is null) continue;
            foreach (var id in ids)
                if (cache.TryGetValue("look:" + id, out Held? held) && held is { Look: var look } && look.OwnerKey == key &&
                    (look.Facts.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase) || look.Repo.Path.Equals(fullName, StringComparison.OrdinalIgnoreCase)) &&
                    (best is null || look.At > best.At))
                    best = look;
        }
        return best;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
