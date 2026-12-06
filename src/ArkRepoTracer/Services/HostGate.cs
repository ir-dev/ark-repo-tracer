using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>
/// Keeps this host a polite guest on the hosts it reads from. Everything that leaves for a repository host
/// passes here first:
/// <list type="bullet">
/// <item>API calls to one host go one at a time, with a pause between them, and are never retried.</item>
/// <item>A host that says "slow down" (429, <c>Retry-After</c>, a spent rate limit) is left alone until the
/// moment it names. Each repeat doubles the wait.</item>
/// <item>Only so many clones run against one host at once (<c>Tracer:MaxClonesPerHost</c>, one by default).</item>
/// <item>The same question asked again within moments is answered from the first answer (<see cref="OnceAsync{T}"/>).</item>
/// </list>
/// </summary>
public sealed class HostGate
{
    /// <summary>The shortest and the longest a host is left alone after it asks for room.</summary>
    public static readonly TimeSpan MinRest = TimeSpan.FromMinutes(1), MaxRest = TimeSpan.FromHours(1);

    private sealed class Lane(int clones)
    {
        public readonly SemaphoreSlim Calls = new(1, 1);
        public readonly SemaphoreSlim Clones = new(clones, clones);
        public DateTimeOffset LastCall = DateTimeOffset.MinValue;
        /// <summary>The host asked everyone coming from here to wait.</summary>
        public DateTimeOffset RestUntil = DateTimeOffset.MinValue;
        /// <summary>This host's own allowance (anonymous, or its metadata token) is spent. A visitor's own token has its own.</summary>
        public DateTimeOffset OwnRestUntil = DateTimeOffset.MinValue;
        /// <summary>What the host last said is left of this host's own allowance, and until when that holds.</summary>
        public long? OwnRemaining;
        public DateTimeOffset OwnRemainingUntil = DateTimeOffset.MinValue;
        public int Strikes;
    }

    private sealed record Held(Lazy<Task<object?>> Work, DateTimeOffset Until);

    private sealed class Turn(SemaphoreSlim held) : IDisposable
    {
        private SemaphoreSlim? _held = held;
        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Release();
    }

    private readonly ConcurrentDictionary<string, Lane> _lanes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Held> _held = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly TimeSpan _pause;
    private readonly int _clones;
    private readonly ILogger<HostGate>? _log;

    public HostGate(IOptions<TracerOptions> options, ILogger<HostGate> log)
        : this(TimeProvider.System, TimeSpan.FromSeconds(1), options.Value.MaxClonesPerHost, log) { }

    internal HostGate(TimeProvider time, TimeSpan pause, int clonesPerHost = 1, ILogger<HostGate>? log = null)
    {
        _time = time;
        _pause = pause;
        _clones = Math.Clamp(clonesPerHost, 1, 16);
        _log = log;
    }

    /// <summary>The one clock everything that paces itself against a host reads.</summary>
    public DateTimeOffset Now => _time.GetUtcNow();

    private Lane Of(string host) => _lanes.GetOrAdd(host, _ => new Lane(_clones));

    // ---------- API calls ----------

    /// <summary>
    /// Waits for this host's turn to be called. Null when the host has asked to be left alone, or when the queue
    /// for it is longer than the caller's patience: the caller goes without its answer rather than asking anyway.
    /// </summary>
    /// <param name="own">The call is made as this host itself (anonymously, or with its metadata token), not with a visitor's credential.</param>
    /// <param name="patience">How long to stand in line. A visitor waiting on a page has less of it than a trace in the background.</param>
    public async Task<IDisposable?> CallAsync(string host, bool own, CancellationToken ct, TimeSpan? patience = null)
    {
        if (Resting(host, own) is not null) return null;
        var lane = Of(host);
        if (!await lane.Calls.WaitAsync(patience ?? TimeSpan.FromSeconds(15), ct)) return null;
        try
        {
            // The answer to the call before this one may have been "slow down".
            if (Resting(host, own) is not null) { lane.Calls.Release(); return null; }
            var wait = lane.LastCall + _pause - _time.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
            lane.LastCall = _time.GetUtcNow();
            return new Turn(lane.Calls);
        }
        catch
        {
            lane.Calls.Release();
            throw;
        }
    }

    /// <summary>Reads what the host said about its limits, on every answer, and remembers a request for room.</summary>
    /// <param name="saysRateLimit">The body of a refusal named a rate limit (GitHub's secondary limits arrive as a plain 403).</param>
    public void Observe(string host, bool own, HttpResponseMessage response, bool saysRateLimit = false)
    {
        var now = _time.GetUtcNow();
        var status = (int)response.StatusCode;
        TimeSpan? retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => null,
        };
        var remaining = Number(response, "x-ratelimit-remaining") ?? Number(response, "ratelimit-remaining");
        var reset = Number(response, "x-ratelimit-reset") ?? Number(response, "ratelimit-reset");
        if (own && remaining is not null)
        {
            var lane = Of(host);
            lock (lane)
            {
                lane.OwnRemaining = remaining;
                lane.OwnRemainingUntil = reset is > 0 ? DateTimeOffset.FromUnixTimeSeconds(reset.Value) : now + MaxRest;
            }
        }

        if (remaining == 0)
        {
            // The allowance is spent: nothing more until it is renewed. That is a fact about one identity.
            var until = reset is > 0 ? DateTimeOffset.FromUnixTimeSeconds(reset.Value) : now + MaxRest;
            until = Clamp(until, now + TimeSpan.FromSeconds(1), now + MaxRest + TimeSpan.FromMinutes(5));
            if (own)
            {
                var lane = Of(host);
                lock (lane) lane.OwnRestUntil = until > lane.OwnRestUntil ? until : lane.OwnRestUntil;
                _log?.LogInformation("{Host}: this host's API allowance is spent. No calls until {Until:HH:mm:ss} UTC", host, until.UtcDateTime);
            }
            return;
        }

        if (status == 503 && (retryAfter is not null || saysRateLimit))
            // The host itself is struggling: everyone waits.
            SlowDown(host, retryAfter);
        else if (status == 429 || status == 403 && (retryAfter is not null || saysRateLimit))
        {
            // Too many asks from one identity. This host's own: its lane rests. A visitor's token: that visitor's look
            // asks nothing more (PlanUsageService stops), and nobody else is made to wait for it.
            if (own) SlowDown(host, retryAfter);
        }
        else if (status < 400)
            lock (Of(host)) Of(host).Strikes = 0;
    }

    /// <summary>
    /// What is left of this host's own allowance with <paramref name="host"/> (anonymous, or its metadata token), as
    /// the host last said; null when it has not said, or its window has since renewed.
    /// </summary>
    public long? OwnRemaining(string host)
    {
        var lane = Of(host);
        lock (lane) return lane.OwnRemainingUntil > _time.GetUtcNow() ? lane.OwnRemaining : null;
    }

    /// <summary>
    /// The host asked for room, over its API or through git. It is left alone for as long as it said, or for a
    /// minute, doubled for every time in a row it has had to ask.
    /// </summary>
    public DateTimeOffset SlowDown(string host, TimeSpan? retryAfter = null)
    {
        var now = _time.GetUtcNow();
        var lane = Of(host);
        lock (lane)
        {
            var backoff = TimeSpan.FromTicks(Math.Min(MaxRest.Ticks, MinRest.Ticks << Math.Min(lane.Strikes, 6)));
            lane.Strikes++;
            var rest = retryAfter is { } asked && asked > backoff ? asked : backoff;
            var until = now + (rest > MaxRest ? MaxRest : rest);
            if (until > lane.RestUntil) lane.RestUntil = until;
            _log?.LogWarning("{Host} asked this host to slow down. Leaving it alone until {Until:HH:mm:ss} UTC", host, lane.RestUntil.UtcDateTime);
            return lane.RestUntil;
        }
    }

    /// <summary>Until when the host is being left alone, or null when it may be called.</summary>
    public DateTimeOffset? Resting(string host, bool own = false)
    {
        if (!_lanes.TryGetValue(host, out var lane)) return null;
        var now = _time.GetUtcNow();
        lock (lane)
        {
            var until = own && lane.OwnRestUntil > lane.RestUntil ? lane.OwnRestUntil : lane.RestUntil;
            return until > now ? until : null;
        }
    }

    /// <summary>"Try again after 14:32 UTC", for a visitor who meets a host that is being left alone.</summary>
    public static string Until(DateTimeOffset until) => until.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";

    // ---------- clones ----------

    /// <summary>Whether a clone from this host would have to wait for another one to finish.</summary>
    public bool CloneWouldWait(string host) => Of(host).Clones.CurrentCount == 0;

    /// <summary>Waits for a berth to clone from this host. Dispose the result when the clone ends.</summary>
    public async Task<IDisposable> CloneAsync(string host, CancellationToken ct)
    {
        var lane = Of(host);
        await lane.Clones.WaitAsync(ct);
        return new Turn(lane.Clones);
    }

    // ---------- debounce ----------

    /// <summary>
    /// Asks once. Callers that arrive while the answer is on its way share it, and so do those that arrive within
    /// <paramref name="keep"/> of the question. The work is not tied to any one caller: one visitor leaving does
    /// not take the answer from the others.
    /// </summary>
    /// <param name="keepIf">An answer this says no to is given to the callers already waiting, and then forgotten.</param>
    public async Task<T> OnceAsync<T>(string key, TimeSpan keep, Func<Task<T>> ask, Func<T, bool>? keepIf = null, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (_held.Count > 256)
            foreach (var (k, old) in _held)
                if (old.Until <= now && old.Work is { IsValueCreated: true, Value.IsCompleted: true }) _held.TryRemove(KeyValuePair.Create(k, old));
        if (_held.TryGetValue(key, out var stale) && stale.Until <= now && stale.Work is { IsValueCreated: true, Value.IsCompleted: true })
            _held.TryRemove(KeyValuePair.Create(key, stale));

        var held = _held.GetOrAdd(key, _ => new Held(new Lazy<Task<object?>>(async () => await ask()), now + keep));
        try
        {
            var answer = (T)(await held.Work.Value.WaitAsync(ct))!;
            if (keepIf is not null && !keepIf(answer)) _held.TryRemove(KeyValuePair.Create(key, held));
            return answer;
        }
        catch (Exception) when (held.Work.Value.IsFaulted || held.Work.Value.IsCanceled)
        {
            _held.TryRemove(KeyValuePair.Create(key, held));
            throw;
        }
    }

    private static long? Number(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values) &&
        long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static DateTimeOffset Clamp(DateTimeOffset value, DateTimeOffset min, DateTimeOffset max) => value < min ? min : value > max ? max : value;
}
