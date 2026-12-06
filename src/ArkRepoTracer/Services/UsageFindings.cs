using System.Globalization;

namespace ArkRepoTracer.Services;

/// <summary>How a signal of the lexicon read on one look.</summary>
public enum SignalState
{
    Bad,          // past the lexicon's "bad" threshold
    Warn,         // past its "warn" threshold
    Clear,        // measured, and below both
    NotRead,      // its facts were not read: the access they need was not lent, or GitHub did not answer
    NotMeasured,  // nothing this app reads can tell (a workflow file, an error message, a budget page)
}

/// <param name="Text">The evidence, with figures; for a signal not read, empty.</param>
/// <param name="Needs">Why it was not read: what to grant, or what GitHub said.</param>
public sealed record SignalReading(LexiconProblem Problem, LexiconSignal Signal, SignalState State, string Text, string? Needs = null)
{
    public bool Fired => State is SignalState.Bad or SignalState.Warn;
}

/// <param name="Fits">It deals with a cause the evidence points at.</param>
/// <param name="Applies">Set when it applies only to registries the account has no package in.</param>
public sealed record FindingResolution(LexiconResolution Resolution, bool Fits, string? Applies, IReadOnlyList<FilledCommand> Commands, IReadOnlyList<LexiconSource> Sources);

/// <summary>One problem of the lexicon that the look's measured facts point at.</summary>
/// <param name="Evidence">The signals that fired, worst first: why it is here.</param>
/// <param name="Causes">The causes those signals point at.</param>
/// <param name="Resolutions">Every resolution of the problem, in the lexicon's order (best first).</param>
public sealed record Finding(LexiconProblem Problem, Tone Tone, IReadOnlyList<SignalReading> Evidence, IReadOnlyList<SignalReading> Clear,
    IReadOnlyList<SignalReading> NotRead, IReadOnlyList<SignalReading> NotMeasured, IReadOnlyList<LexiconCause> Causes, IReadOnlyList<FindingResolution> Resolutions);

/// <summary>
/// The lexicon's problems, held against one look. A signal fires only from what was measured: storage against what the
/// plan includes, live artifacts and how long they are kept, which repository holds the storage, package versions,
/// untagged and old versions, private packages of public repositories, the cache against its limit, the pace of
/// compute, Git LFS. A signal whose facts need access nobody lent is "not read", with what to grant, and never fine.
/// Without access the findings still run on what anyone may see (this repository's artifacts, cache and size).
/// <para>
/// Each signal plays one part. A meter (usage against an allowance or a limit) reports its problem at its own level.
/// A share (one repository's part of a meter) reports it only when that repository alone is past the allowance. A
/// pointer (many versions, a private package of a public repository) reports it, as worth watching, only at the
/// lexicon's "bad". An explainer (which half of the meter, how long artifacts are kept) never reports a problem on its
/// own: it explains one that is reported. Where the plan is not known, a figure is held against the smallest and the
/// largest allowance of the plans the account could be on, and says so.
/// </para>
/// Pure: it reads the look and the lexicon and asks nobody anything. Nothing of it is stored.
/// </summary>
public sealed class UsageFindings
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const double GiB = 1024.0 * 1024 * 1024;

    public bool Available { get; private init; }
    /// <summary>Why there are no findings at all, when the lexicon could not be used.</summary>
    public string? Unavailable { get; private init; }
    public IReadOnlyList<Finding> Findings { get; private init; } = [];
    /// <summary>Signals of problems that were not reported, not read for want of access: what more access would show.</summary>
    public IReadOnlyList<SignalReading> NotRead { get; private init; } = [];
    /// <summary>Every signal, as it read.</summary>
    public IReadOnlyList<SignalReading> Signals { get; private init; } = [];
    /// <summary>Which half of the shared storage meter is to blame: artifacts, packages, or null when it is not known.</summary>
    public string? Culprit { get; private init; }
    public string? CulpritWhy { get; private init; }
    public LexiconDocument? Lexicon { get; private init; }
    /// <summary>What to do about what Plan health finds over or worth watching, in plain words (see <see cref="UsageRecommendations"/>).</summary>
    public IReadOnlyList<PlanAdvice> Advice { get; private init; } = [];

    private enum Role { Meter, Share, Pointer, Explainer }

    private static readonly Dictionary<string, Role> Roles = new(StringComparer.Ordinal)
    {
        ["pkg-storage-accrued"] = Role.Meter, ["pkg-storage-held-now"] = Role.Meter, ["art-storage-accrued"] = Role.Meter,
        ["art-live-bytes-private"] = Role.Meter, ["art-leftover-names"] = Role.Meter, ["art-upload-rate"] = Role.Meter,
        ["shared-live-artifacts-private"] = Role.Meter, ["shared-accrued"] = Role.Meter, ["shared-held-now"] = Role.Meter,
        ["cache-repo-size"] = Role.Meter, ["cache-billed"] = Role.Meter, ["compute-pace"] = Role.Meter, ["lfs-usage-rows"] = Role.Meter,
        ["repo-disk-usage"] = Role.Meter, ["transfer-accrued"] = Role.Meter, ["billing-net-amount"] = Role.Meter,

        ["pkg-storage-by-repo"] = Role.Share, ["shared-split"] = Role.Share, ["shared-by-repo"] = Role.Share,
        ["compute-top-repo"] = Role.Share, ["lfs-by-repo"] = Role.Share, ["transfer-by-repo"] = Role.Share,

        ["pkg-version-count"] = Role.Pointer, ["pkg-private-in-public-repo"] = Role.Pointer, ["pkg-archived-repo"] = Role.Pointer,
        ["pkg-prerelease-share"] = Role.Pointer, ["pkg-publish-frequency"] = Role.Pointer,

        ["pkg-storage-unattributed"] = Role.Explainer, ["pkg-artifact-share"] = Role.Explainer, ["pkg-no-private-metered"] = Role.Explainer,
        ["pkg-container-count"] = Role.Explainer, ["pkg-untagged-container-versions"] = Role.Explainer, ["art-retention-days"] = Role.Explainer,
        ["art-duplicates"] = Role.Explainer, ["art-side-uploads"] = Role.Explainer, ["art-public-share"] = Role.Explainer,
        ["shared-private-packages"] = Role.Explainer,
    };

    public static UsageFindings Evaluate(UsageReading reading, UsageLexicon lexicon)
    {
        if (!lexicon.IsValid || lexicon.Document is not { } lex)
            return new UsageFindings { Unavailable = "The usage lexicon failed its integrity check, so findings are left out. Everything measured is still shown." };

        var c = new Context(reading);
        var results = new Dictionary<string, SignalReading>(StringComparer.Ordinal);
        // Meters and shares first: some explainers say more once the meters are known.
        foreach (var pass in new[] { false, true })
            foreach (var problem in lex.Problems)
                foreach (var signal in problem.Signals)
                {
                    var late = Roles.TryGetValue(signal.Id, out var role) && role is Role.Pointer or Role.Explainer;
                    if (late != pass) continue;
                    var (state, text, needs) = Read(signal.Id, c, results);
                    results[signal.Id] = new SignalReading(problem, signal, state, text, needs);
                }

        // Which half of the shared meter is to blame, when the facts say.
        string? culprit = null, why = null;
        if (c.BillRead && c.ActGbh + c.PkgGbh > 0)
        {
            culprit = c.ActGbh >= c.PkgGbh ? "artifacts" : "packages";
            why = $"This month's bill: artifacts {Pct(c.ActGbh / (c.ActGbh + c.PkgGbh))}, packages {Pct(c.PkgGbh / (c.ActGbh + c.PkgGbh))} of the shared storage.";
        }
        else if (Is(results, "shared-live-artifacts-private", SignalState.Bad) || Is(results, "art-leftover-names", SignalState.Bad))
        {
            culprit = "artifacts";
            why = "This repository's live artifacts alone are more than the plan includes, so artifacts are to blame whatever the warning says.";
        }
        else if (Is(results, "pkg-no-private-metered", SignalState.Bad))
        {
            culprit = "artifacts";
            why = "No private package exists in a registry GitHub bills, so Packages cannot be the billed half.";
        }

        var values = UsageCommands.Values(new CommandValues(reading.Snapshot.Facts.Owner, reading.IsOrg, reading.Snapshot.Facts.FullName));
        var findings = new List<(Finding Finding, double Rank, int Order)>();
        var order = 0;
        foreach (var problem in lex.Problems)
        {
            order++;
            var mine = problem.Signals.Select(s => results[s.Id]).ToList();
            var raised = mine.Where(r => r.Fired && Raises(r)).ToList();
            if (raised.Count == 0) continue;
            var tone = raised.Any(r => r.State == SignalState.Bad && Roles.TryGetValue(r.Signal.Id, out var role) && role is Role.Meter or Role.Share) ? Tone.Bad : Tone.Warn;
            var fired = mine.Where(r => r.Fired).OrderBy(r => r.State).ThenByDescending(r => Raises(r)).ToList();
            var firedIds = fired.Select(r => r.Signal.Id).ToHashSet(StringComparer.Ordinal);
            var causes = problem.Causes.Where(x => x.Signal is not null && firedIds.Contains(x.Signal)).ToList();
            var causeIds = causes.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var resolutions = problem.Resolutions.Where(lexicon.Resolutions.ContainsKey).Select(id => lexicon.Resolutions[id])
                .Select(r => Resolve(r, causeIds, reading, values, lex, lexicon)).ToList();
            var finding = new Finding(problem, tone, fired,
                mine.Where(r => r.State == SignalState.Clear).ToList(),
                mine.Where(r => r.State == SignalState.NotRead).ToList(),
                mine.Where(r => r.State == SignalState.NotMeasured).ToList(),
                causes, resolutions);

            // The half of the meter that is to blame comes before the meter itself, and the meter before the other half.
            var bonus = (culprit, problem.Id) switch
            {
                ("artifacts", "actions.storage.artifacts") or ("packages", "packages.storage.excessive") => 3,
                (_, "storage.shared.over-plan") => 2,
                _ => 0,
            };
            findings.Add((finding, (tone == Tone.Bad ? 20 : 10) + bonus, order));
        }

        var reported = findings.Select(f => f.Finding.Problem.Id).ToHashSet(StringComparer.Ordinal);
        // Which half is to blame is said only where there is a storage problem to blame it for.
        var storage = reported.Overlaps(["storage.shared.over-plan", "actions.storage.artifacts", "packages.storage.excessive"]);
        var ordered = findings.OrderByDescending(f => f.Rank).ThenBy(f => f.Order).Select(f => f.Finding).ToList();
        return new UsageFindings
        {
            Available = true,
            Lexicon = lex,
            Culprit = storage ? culprit : null,
            CulpritWhy = storage ? why : null,
            Signals = results.Values.ToList(),
            Findings = ordered,
            NotRead = results.Values.Where(r => r.State == SignalState.NotRead && !reported.Contains(r.Problem.Id)).ToList(),
            Advice = UsageRecommendations.For(reading, ordered, lexicon),
        };
    }

    private static bool Is(Dictionary<string, SignalReading> results, string id, SignalState state) =>
        results.TryGetValue(id, out var r) && r.State == state;

    /// <summary>Whether a fired signal reports its problem on its own (see the class's remarks).</summary>
    private static bool Raises(SignalReading r) => Roles.GetValueOrDefault(r.Signal.Id, Role.Explainer) switch
    {
        Role.Meter => true,
        Role.Share or Role.Pointer => r.State == SignalState.Bad,
        _ => false,
    };

    /// <summary>
    /// Resolutions whose commands are about another repository than the one traced: a dormant fork the scan finds. Their
    /// {repo} is left for the reader to fill in, so nothing that turns Actions off is ever filled in for this repository.
    /// </summary>
    private static readonly HashSet<string> NotThisRepository = new(StringComparer.Ordinal) { "actions.disarm-dormant-fork-workflows" };

    /// <summary>A resolution's own rule for the package it is about: the one its check found.</summary>
    /// <param name="Picks">Whether a package is one the resolution is about.</param>
    /// <param name="Worst">Which of those comes first; null keeps the ranking's order.</param>
    /// <param name="Strict">The resolution is about these packages alone: with none found, no package goes into any of its commands.</param>
    private sealed record TargetRule(Func<PackageFacts, DateTimeOffset, bool> Picks, Func<PackageFacts, int>? Worst = null, bool Strict = false);

    /// <summary>
    /// The resolutions with a rule of their own for their package. Only a package such a rule chose goes into a command
    /// that deletes; a resolution without one leaves the package of its destructive commands for the reader to fill in.
    /// </summary>
    private static readonly Dictionary<string, TargetRule> Targets = new(StringComparer.Ordinal)
    {
        // Whole packages: only one of an archived or deleted repository, or left dormant (pkg-archived-repo's own test), the gone ones first.
        ["packages.delete-archived-repo-packages"] = new((p, now) => p.Private && Dormant(p, now), p => p.Repository is null || p.RepositoryArchived == true ? 1 : 0, Strict: true),
        // Untagged container versions: the container whose versions read carry the most untagged ones.
        ["packages.delete-untagged-container-versions"] = new((p, _) => p.IsContainer && p.Versions is { Untagged: > 0 }, p => p.Versions!.Untagged),
        // Old versions: the billed package keeping the most versions, past pkg-version-count's warning (more than 10).
        ["packages.delete-old-versions-api"] = new((p, _) => p.Metered && p.VersionCount > 10),
        ["packages.retention-workflow"] = new((p, _) => p.Metered && p.VersionCount > 10),
        // Pre-releases: the billed package whose versions read hold the most.
        ["packages.delete-prerelease-versions"] = new((p, _) => p.Metered && p.Versions is { PreReleases: > 0 }, p => p.Versions!.PreReleases),
    };

    /// <summary>A private package of an archived or deleted repository, or of none, or not updated for a year.</summary>
    internal static bool Dormant(PackageFacts p, DateTimeOffset now) =>
        p.Repository is null || p.RepositoryArchived == true || p.Updated < now.AddYears(-1);

    private static FindingResolution Resolve(LexiconResolution r, IReadOnlySet<string> causes, UsageReading reading,
        IReadOnlyDictionary<string, string> values, LexiconDocument lex, UsageLexicon lexicon)
    {
        var any = r.AppliesTo.Contains("any");
        bool Applies(PackageFacts p) => any || r.AppliesTo.Contains(p.Type);
        var packages = reading.Snapshot.Packages?.Packages ?? [];
        var now = reading.Snapshot.At.ToUniversalTime();

        // The package the resolution's own rule chooses, if it has one: the only one a command that deletes may name.
        PackageFacts? target = null;
        if (Targets.TryGetValue(r.Id, out var rule))
        {
            var found = packages.Where(p => Applies(p) && rule.Picks(p, now));
            target = (rule.Worst is { } worst ? found.OrderByDescending(worst) : found).FirstOrDefault();
        }
        // The read-only steps take it too, or else the first of the ranking (billed first, then private, most versions first) the resolution applies to.
        var subject = target ?? (rule is { Strict: true } ? null : packages.FirstOrDefault(p => p.Private && Applies(p)) ?? packages.FirstOrDefault(Applies));
        if (NotThisRepository.Contains(r.Id)) values = values.Where(kv => kv.Key != "{repo}").ToDictionary(kv => kv.Key, kv => kv.Value);

        string? applies = null;
        if (!any && reading.Snapshot.Packages is not null && !packages.Any(p => r.AppliesTo.Contains(p.Type)))
            applies = $"Applies to {string.Join(", ", r.AppliesTo)} packages; none was listed for this account.";
        return new FindingResolution(r, r.Fixes.Any(causes.Contains), applies,
            UsageCommands.For(r, With(values, subject, reading.IsOrg), lex.Placeholders, With(values, target, reading.IsOrg)),
            r.Sources.Where(lexicon.Sources.ContainsKey).Select(s => lexicon.Sources[s]).ToList());
    }

    /// <summary>The look's values with a package's own (its name, escaped name and type), each checked; the values alone without one.</summary>
    private static IReadOnlyDictionary<string, string> With(IReadOnlyDictionary<string, string> values, PackageFacts? package, bool isOrg) =>
        package is null ? values : values.Concat(UsageCommands.Values(new CommandValues(null, isOrg, null, package.Name, package.Type)))
            .GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Last().Value);

    // ---------- the facts a signal reads ----------

    /// <summary>An allowance of the plan: the plan's own, or, when the plan is not known, the least and the most the plans of this kind of account include.</summary>
    private sealed record Allowance(double? Exact, string? Plan, double Min, string MinPlan, double Max, string MaxPlan, Func<double, string> Show);

    private sealed class Context
    {
        public UsageReading R { get; }
        public UsageSnapshot S => R.Snapshot;
        public DateTimeOffset Now => S.At.ToUniversalTime();
        public bool BillRead => S.Billing is not null;
        public Ask? BillAsk => S.Asks.FirstOrDefault(a => a.Key == "billing");
        public double T => R.HoursInMonth;
        public double G => R.HoursGone;
        public double Left => Math.Max(0, T - G);
        public double M => R.MonthGone;
        public double ActGbh { get; }
        public double PkgGbh { get; }
        public Allowance Storage { get; }
        public Allowance Transfer { get; }
        public Allowance LfsStorage { get; }
        public Allowance LfsBandwidth { get; }
        public Allowance Compute { get; }

        public Context(UsageReading reading)
        {
            R = reading;
            var rows = S.Billing?.ByRepository ?? [];
            ActGbh = rows.Where(r => r.Meter == "actions-storage").Sum(r => r.Quantity);
            PkgGbh = rows.Where(r => r.Meter == "packages-storage").Sum(r => r.Quantity);
            Storage = Of(p => p.SharedStorageGb, UsageReading.Gb);
            Transfer = Of(p => p.PackagesTransferGb, UsageReading.Gb);
            LfsStorage = Of(p => p.LfsStorageGib, UsageReading.Gb);
            LfsBandwidth = Of(p => p.LfsBandwidthGib, UsageReading.Gb);
            Compute = Of(p => (double)p.IncludedComputeUsd, v => UsageReading.Money((decimal)v));
        }

        private Allowance Of(Func<GitHubPlans.Plan, double> pick, Func<double, string> show)
        {
            var plans = GitHubPlans.For(R.IsOrg);
            var least = plans.MinBy(pick)!;
            var most = plans.MaxBy(pick)!;
            return new Allowance(R.Plan is { } p ? pick(p) : null, R.Plan is null ? null : R.PlanName, pick(least), least.Name, pick(most), most.Name, show);
        }

        public IEnumerable<RepoUsage> Rows(params string[] meters) => (S.Billing?.ByRepository ?? []).Where(r => meters.Contains(r.Meter));
        public decimal Net(params string[] meters) => Rows(meters).Sum(r => r.Net);
        public decimal Gross(params string[] meters) => Rows(meters).Sum(r => r.Gross);
    }

    private static (SignalState, string, string?) NotReadFrom(Ask? ask, string what) => (SignalState.NotRead, "", ask switch
    {
        { State: AskState.Locked, Needs: { } needs } => $"{what} needs {needs}",
        { State: AskState.Refused, Needs: { } needs } => $"{what} was refused: grant {needs}" + (ask.Note is { } n ? $". {n}" : ""),
        { Note: { Length: > 0 } note } => $"{what} was not read: {note}",
        _ => $"{what} was not read",
    });

    private static (SignalState, string, string?) NoBill(Context c) => NotReadFrom(c.BillAsk, "This month's bill");
    private static (SignalState, string, string?) NoArtifacts(Context c) => NotReadFrom(c.S.Asks.FirstOrDefault(a => a.Key == "artifacts"), "This repository's artifacts");
    private static (SignalState, string, string?) NoPackages(Context c) => NotReadFrom(c.S.Asks.FirstOrDefault(a => a.Key == "packages"), "The owner's packages");

    private static (SignalState, string, string?) Done(SignalState state, string text) => (state, text, null);

    /// <summary>
    /// Why finding no such package in the list does not show there is none, or null when it does. A registry may not have
    /// been listed (a rate limit, the call budget, an error); GitHub lists only the packages the token's account may see,
    /// so a list that is not the owner's own view may leave private ones out; and for the billed registries, Packages
    /// storage on this month's bill means billed packages were there, whatever the list says.
    /// </summary>
    /// <param name="billed">Only the registries GitHub bills matter to the check (npm, Maven, NuGet, RubyGems).</param>
    private static (SignalState, string, string?)? Unseen(Context c, PackagesFacts p, bool billed)
    {
        var missing = billed ? PlanUsageService.PackageTypes.Where(t => PackageFacts.MeteredTypes.Contains(t) && !p.TypesRead.Contains(t)).ToList() : p.TypesNotRead.ToList();
        if (missing.Count > 0)
            return (SignalState.NotRead, "", $"Not every {(billed ? "billed " : "")}registry was listed (not listed: {string.Join(", ", missing)}), so finding none is not knowing there is none");
        if (billed && c.BillRead && c.PkgGbh > 0)
            return (SignalState.NotRead, "", "The bill shows Packages storage this month, yet no private package of a billed registry is listed: some are hidden from this token, or were deleted this month");
        return c.R.PackagesHidden is { } hidden ? (SignalState.NotRead, "", hidden) : null;
    }

    /// <summary>
    /// A figure against an allowance. With the plan known, the rule decides. Without it, a figure past the rule with the
    /// largest allowance is past it whatever the plan; one past it only with the smallest is worth watching, and says so.
    /// </summary>
    private static (SignalState, string) Judge(Allowance a, Func<double, SignalState> rule)
    {
        if (a.Exact is { } exact) return (rule(exact), $"{a.Show(exact)} included on {a.Plan}");
        var lenient = rule(a.Max);
        var strict = rule(a.Min);
        if (lenient == SignalState.Bad) return (SignalState.Bad, $"more than any plan of this kind includes (at most {a.Show(a.Max)}, on {a.MaxPlan}); the plan was not read");
        if (lenient == SignalState.Warn) return (SignalState.Warn, $"close to the most any plan of this kind includes ({a.Show(a.Max)}, on {a.MaxPlan}); the plan was not read");
        if (strict != SignalState.Clear) return (SignalState.Warn, $"past what {a.MinPlan} includes ({a.Show(a.Min)}), within {a.MaxPlan}'s {a.Show(a.Max)}; the plan was not read, so pick it to judge");
        return (SignalState.Clear, $"within {a.Show(a.Min)}, the least any plan of this kind includes");
    }

    private static string Pct(double f) => (f * 100).ToString("0", Inv) + "%";
    private static string Gb(double gb) => UsageReading.Gb(gb);
    private static string GbMonth(double gb) => gb.ToString(gb < 10 ? "0.##" : "0.#", Inv) + " GB-month";
    private static string Bytes(double bytes) => Fmt.Bytes((long)Math.Round(bytes));
    private static string Days(double d) => d.ToString("0.#", Inv) + (Math.Abs(d - 1) < 0.05 ? " day" : " days");

    /// <summary>One storage meter this month: accrued so far, heading for, against the allowance. GB-hours over the month's hours are GB-months.</summary>
    private static (SignalState, string, string?) Accrual(Context c, double gbh, double? heldGb, string what, decimal net)
    {
        var accrued = gbh / c.T;
        var projected = heldGb is { } h ? (gbh + h * c.Left) / c.T : gbh / c.G;
        var (state, against) = Judge(c.Storage, inc => net > 0 || accrued > inc ? SignalState.Bad : projected >= 0.9 * inc ? SignalState.Warn : SignalState.Clear);
        var held = c.R.HeldNow;
        return Done(state, $"{what}: {GbMonth(accrued)} accrued so far this month, heading for about {GbMonth(projected)} " +
                           (heldGb is not null && held is { } d ? $"at the {Gb(heldGb.Value)} held on {d.Day.ToString("d MMM", Inv)}" : "if the month goes on as it has") +
                           $"; {against}." + (net > 0 ? $" Billed so far: {UsageReading.Money(net)}." : ""));
    }

    /// <summary>One meter split by repository: the largest part, and whether it alone is past the allowance.</summary>
    /// <param name="alone">The largest part as it is held against the allowance (given as the second argument): projected, or as it is.</param>
    private static (SignalState, string, string?) ByRepository(Context c, string what, string[] meters, Allowance allowance, Func<double, double, double> alone, Func<double, string> show)
    {
        if (!c.BillRead) return NoBill(c);
        var parts = c.Rows(meters).GroupBy(r => r.Repository ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(g => (Repo: g.Key.Length == 0 ? "(no repository)" : g.First().Repository!, Amount: meters.Contains("actions-compute") ? (double)g.Sum(r => r.Gross) : g.Sum(r => r.Quantity)))
            .OrderByDescending(p => p.Amount).ToList();
        var total = parts.Sum(p => p.Amount);
        if (total <= 0) return Done(SignalState.Clear, $"Nothing counted for {what} this month.");
        var top = parts[0];
        var share = top.Amount / total;
        var (state, against) = Judge(allowance, inc => alone(top.Amount, inc) > inc ? SignalState.Bad : share > 0.5 ? SignalState.Warn : SignalState.Clear);
        var others = parts.Skip(1).Take(2).Select(p => $"{p.Repo} {Pct(p.Amount / total)}").ToList();
        return Done(state, $"{top.Repo} holds {Pct(share)} of {what} ({show(top.Amount)})" + (others.Count > 0 ? $"; then {string.Join(", ", others)}" : "") +
                           (state == SignalState.Bad ? $"; on its own it is past the allowance: {against}." : "."));
    }

    private static (SignalState, string, string?) Read(string id, Context c, Dictionary<string, SignalReading> results)
    {
        var s = c.S;
        var held = c.R.HeldNow;
        switch (id)
        {
            // ---- the shared storage meter ----
            case "shared-accrued":
                return !c.BillRead ? NoBill(c) : Accrual(c, c.ActGbh + c.PkgGbh, held is { } h ? h.ActionsGb + h.PackagesGb : null, "Actions and Packages storage",
                    c.Net("actions-storage", "packages-storage"));
            case "art-storage-accrued":
                if (!c.BillRead) return NoBill(c);
                // The meter is shared, but this check reports the artifacts' problem: with no artifact storage at all it has none to report.
                if (c.ActGbh <= 0) return Done(SignalState.Clear, c.PkgGbh > 0
                    ? "No Actions artifact storage on the bill this month: the shared storage is all packages."
                    : "No Actions artifact storage on the bill this month.");
                return Accrual(c, c.ActGbh + c.PkgGbh, held is { } h2 ? h2.ActionsGb + h2.PackagesGb : null, "Artifacts and packages together",
                    c.Net("actions-storage"));
            case "pkg-storage-accrued":
                return !c.BillRead ? NoBill(c) : Accrual(c, c.PkgGbh, held?.PackagesGb, "Packages storage", c.Net("packages-storage"));
            case "shared-held-now":
            case "pkg-storage-held-now":
            {
                if (!c.BillRead) return NoBill(c);
                if (held is not { } day) return (SignalState.NotRead, "", "The bill has no whole day of storage yet this month: today is still being counted");
                var gb = id == "shared-held-now" ? day.ActionsGb + day.PackagesGb : day.PackagesGb;
                var (state, against) = Judge(c.Storage, inc => gb > inc ? SignalState.Bad : gb > 0.9 * inc ? SignalState.Warn : SignalState.Clear);
                return Done(state, $"{Gb(gb)} held on {day.Day.ToString("d MMM", Inv)}, the latest whole day on the bill; {against}.");
            }
            case "shared-split":
            {
                if (!c.BillRead) return NoBill(c);
                var all = c.ActGbh + c.PkgGbh;
                if (all <= 0) return Done(SignalState.Clear, "Nothing was stored on the shared meter this month.");
                var half = Math.Max(c.ActGbh, c.PkgGbh);
                var (state, against) = Judge(c.Storage, inc => half / c.T > inc ? SignalState.Bad : half / all > 0.75 ? SignalState.Warn : SignalState.Clear);
                return Done(state, $"Artifacts {Gb(c.ActGbh / c.G)} on average this month ({Pct(c.ActGbh / all)}), packages {Gb(c.PkgGbh / c.G)} ({Pct(c.PkgGbh / all)})" +
                                   (state == SignalState.Bad ? $"; the larger half alone is past the allowance: {against}." : "."));
            }
            case "shared-by-repo":
                return ByRepository(c, "the shared storage", ["actions-storage", "packages-storage"], c.Storage, (q, _) => q / c.T, q => Gb(q / c.G) + " on average");
            case "pkg-storage-by-repo":
                return ByRepository(c, "the Packages storage", ["packages-storage"], c.Storage, (q, _) => q / c.T, q => Gb(q / c.G) + " on average");
            case "pkg-storage-unattributed":
            {
                if (!c.BillRead) return NoBill(c);
                if (c.PkgGbh <= 0) return Done(SignalState.Clear, "No Packages storage this month.");
                var none = c.Rows("packages-storage").Where(r => r.Repository is null).Sum(r => r.Quantity);
                if (none <= 0) return Done(SignalState.Clear, "Every part of the Packages storage is tied to a repository.");
                var largest = c.Rows("packages-storage").GroupBy(r => r.Repository ?? "").Select(g => (g.Key, Sum: g.Sum(r => r.Quantity))).MaxBy(g => g.Sum).Key.Length == 0;
                return Done(largest ? SignalState.Bad : SignalState.Warn,
                    $"{Pct(none / c.PkgGbh)} of the Packages storage ({Gb(none / c.G)} on average) belongs to packages linked to no repository" + (largest ? ", the largest part of it." : "."));
            }
            case "pkg-artifact-share":
            {
                if (!c.BillRead) return NoBill(c);
                var all = c.ActGbh + c.PkgGbh;
                if (all <= 0) return Done(SignalState.Clear, "Nothing was stored on the shared meter this month.");
                var share = c.ActGbh / all;
                return Done(c.ActGbh > c.PkgGbh ? SignalState.Bad : share > 0.25 ? SignalState.Warn : SignalState.Clear,
                    $"Artifacts are {Pct(share)} of the shared storage this month" + (c.ActGbh > c.PkgGbh ? ": the storage problem is mainly artifacts." : "."));
            }

            // ---- artifacts: this repository's, as anyone may see them for a public one ----
            case "shared-live-artifacts-private":
            case "art-live-bytes-private":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (!s.Facts.Private) return Done(SignalState.Clear, "This repository is public: its artifacts are treated as free. Other repositories need a look of their own.");
                var gb = a.LiveBytes / GiB;
                var (state, against) = Judge(c.Storage, inc => gb > inc ? SignalState.Bad : gb > inc / 2 ? SignalState.Warn : SignalState.Clear);
                return Done(state, $"{Fmt.Bytes(a.LiveBytes)} in {Fmt.Count(a.Live, "live artifact")} in this private repository" +
                                   (a.Read < a.Total ? $" (the newest {Fmt.N(a.Read)} of {Fmt.N(a.Total)} read, so at least that)" : "") +
                                   $"; {against}. Other private repositories are not in this figure: each needs a look of its own.");
            }
            case "art-leftover-names":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (!s.Facts.Private) return Done(SignalState.Clear, "This repository is public: its artifacts are treated as free.");
                var since = c.Now.AddDays(-PlanUsageService.RecentDays);
                var left = a.Groups.Where(g => g.Live > 0 && g.NewestUpload is { } n && n < since).OrderByDescending(g => g.LiveBytes).ToList();
                if (left.Count == 0) return Done(SignalState.Clear, $"No live artifacts left behind: every name pattern still holding live artifacts was uploaded in the last {PlanUsageService.RecentDays} days.");
                var bytes = left.Sum(g => g.LiveBytes) / GiB;
                var (state, against) = Judge(c.Storage, inc => bytes > inc / 2 ? SignalState.Bad : bytes > inc / 10 ? SignalState.Warn : SignalState.Clear);
                var named = left.Take(3).Select(g => $"{g.Pattern} ({Fmt.Bytes(g.LiveBytes)} in {Fmt.Count(g.Live, "live artifact")}, last uploaded {Fmt.Ago(g.NewestUpload!.Value, c.Now)})");
                return Done(state, $"{Fmt.Bytes(left.Sum(g => g.LiveBytes))} in live artifacts whose name pattern has not been uploaded for {PlanUsageService.RecentDays} days or more, " +
                                   $"so a workflow that no longer uploads them left them behind: {string.Join("; ", named)}{(left.Count > 3 ? $"; and {left.Count - 3} more" : "")}. Against the allowance: {against}.");
            }
            case "art-upload-rate":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (!s.Facts.Private) return Done(SignalState.Clear, "This repository is public: its artifacts are treated as free.");
                if (a.RecentCount == 0) return Done(SignalState.Clear, $"Nothing was uploaded in the last {PlanUsageService.RecentDays} days.");
                var keep = a.RetentionDays ?? 90;
                var daily = a.RecentBytes / (double)PlanUsageService.RecentDays;
                var steady = daily * keep / GiB;
                var (state, against) = Judge(c.Storage, inc => steady > inc ? SignalState.Bad : steady > inc / 2 ? SignalState.Warn : SignalState.Clear);
                return Done(state, $"About {Bytes(daily)} a day uploaded over the last {PlanUsageService.RecentDays} days ({Fmt.Count(a.RecentCount, "artifact")}), kept {Days(keep)}: " +
                                   $"about {Bytes(steady * GiB)} held if nothing changes{(a.RecentCut ? " (at least: only the newest were read)" : "")}; {against}.");
            }
            case "art-retention-days":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (a.RetentionDays is not { } d) return Done(SignalState.Clear, "No live artifact to read the retention from.");
                return Done(d >= 89.5 ? SignalState.Bad : d > 14 ? SignalState.Warn : SignalState.Clear,
                    $"The newest live artifacts are kept {Days(d)} from upload to expiry" +
                    (d >= 89.5 ? ": GitHub's 90-day default, so the upload steps set no retention-days and the repository's default was never lowered." : "."));
            }
            case "art-duplicates":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (a.RunsWithDuplicates == 0) return Done(SignalState.Clear, $"No run among the {Fmt.N(a.RunsRead)} read stored two near-identical artifacts.");
                var every = a.RunsWithDuplicates >= 5 && a.RunsWithDuplicates * 2 > a.RunsRead;
                return Done(every ? SignalState.Bad : SignalState.Warn,
                    $"{Fmt.Count(a.RunsWithDuplicates, "run")} of the {Fmt.N(a.RunsRead)} read stored two or more artifacts within 1% of each other's size (a megabyte or more): likely the same output twice, such as matrix legs.");
            }
            case "art-side-uploads":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (a.BuildRecords == 0) return Done(SignalState.Clear, "No Docker build records (.dockerbuild) among the live artifacts.");
                var many = a.BuildRecordsKept90Days >= 10;
                return Done(many ? SignalState.Bad : a.BuildRecordsOlderThan3Days > 0 ? SignalState.Warn : SignalState.Clear,
                    $"{Fmt.Count(a.BuildRecords, "Docker build record")} (.dockerbuild) live, uploaded by the build action on its own; {Fmt.N(a.BuildRecordsOlderThan3Days)} older than 3 days, {Fmt.N(a.BuildRecordsKept90Days)} kept 90 days.");
            }
            case "art-public-share":
            {
                if (s.Artifacts is not { } a) return NoArtifacts(c);
                if (s.Facts.Private || a.LiveBytes == 0) return Done(SignalState.Clear, s.Facts.Private ? "This repository is private: its artifacts count." : "No live artifacts here.");
                return Done(SignalState.Warn, $"{Fmt.Bytes(a.LiveBytes)} of live artifacts in this public repository: treated as free, so probably not on the bill.");
            }

            // ---- packages ----
            case "pkg-no-private-metered":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var metered = p.Packages.Where(x => x.Metered).ToList();
                if (metered.Count > 0)
                    return Done(SignalState.Clear, $"{Fmt.Count(metered.Count, "private package")} in registries GitHub bills ({string.Join(", ", metered.Select(x => x.Type).Distinct())}), with {Fmt.Count(metered.Sum(x => x.VersionCount), "version")}.");
                if (Unseen(c, p, billed: true) is { } unseen) return unseen;
                return Done(SignalState.Bad, "No private npm, NuGet, Maven/Gradle or RubyGems package exists: Packages cannot be the billed half, so the storage is Actions artifacts.");
            }
            case "shared-private-packages":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var metered = p.Packages.Where(x => x.Metered).ToList();
                if (metered.Count > 0)
                    return Done(SignalState.Warn, $"{Fmt.Count(metered.Count, "private package")} in billed registries with {Fmt.Count(metered.Sum(x => x.VersionCount), "version")}: ranked under Packages.");
                if (Unseen(c, p, billed: true) is { } unseen) return unseen;
                var over = new[] { "shared-accrued", "shared-held-now", "shared-live-artifacts-private" }.Any(i => Is(results, i, SignalState.Bad));
                return Done(over ? SignalState.Bad : SignalState.Clear, over
                    ? "None exists while the storage meter is over: the cause is Actions artifacts."
                    : "No private package in a billed registry: Packages cannot be the billed half.");
            }
            case "pkg-version-count":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var metered = p.Packages.Where(x => x.Metered).OrderByDescending(x => x.VersionCount).ToList();
                if (metered.Count == 0) return Unseen(c, p, billed: true) ?? Done(SignalState.Clear, "No private package in a billed registry.");
                var top = metered[0];
                var more = metered.Skip(1).Count(x => x.VersionCount > 10);
                return Done(top.VersionCount > 100 ? SignalState.Bad : top.VersionCount > 10 ? SignalState.Warn : SignalState.Clear,
                    $"{top.Name} ({top.Type}, private) keeps {Fmt.Count(top.VersionCount, "version")}" + (more > 0 ? $"; {Fmt.Count(more, "more private package")} keep more than 10." : ".") +
                    (top.VersionCount > 100 ? " One run of actions/delete-package-versions deletes at most 100." : ""));
            }
            case "pkg-private-in-public-repo":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                // Maven and Gradle packages follow their repository's visibility, so they cannot be private in a public one.
                var found = p.Packages.Where(x => x.Private && x.RepositoryPublic == true && x.Type != "maven").ToList();
                if (found.Count == 0) return Unseen(c, p, billed: false) ?? Done(SignalState.Clear, "No private package is linked to a public repository.");
                var top = TopPackagesRepositories(c);
                var nearTop = found.Any(x => top.Any(r => PlanUsageService.RepoMatches(r, x.Repository!)));
                return Done(nearTop ? SignalState.Bad : SignalState.Warn,
                    $"{Fmt.Count(found.Count, "private package")} linked to a public repository: {string.Join(", ", found.Take(4).Select(x => $"{x.Name} ({x.Type}, {x.Repository})"))}{(found.Count > 4 ? ", …" : "")}. Made public, they would be free to store and to download" +
                    (nearTop ? "; one of them is in a repository near the top of the Packages storage." : "."));
            }
            case "pkg-archived-repo":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var found = p.Packages.Where(x => x.Private && Dormant(x, c.Now)).ToList();
                if (found.Count == 0) return Unseen(c, p, billed: false) ?? Done(SignalState.Clear, "Every private package belongs to a live repository and was updated within the year.");
                var top = TopPackagesRepositories(c);
                var nearTop = found.Any(x => x.Repository is { } r && top.Any(t => PlanUsageService.RepoMatches(t, r)));
                var gone = found.Count(x => x.Repository is null || x.RepositoryArchived == true);
                return Done(nearTop ? SignalState.Bad : SignalState.Warn,
                    $"{Fmt.Count(found.Count, "private package")} of an archived or deleted repository, or not updated for a year: " +
                    string.Join(", ", found.Take(4).Select(x => $"{x.Name} ({(x.Repository is null ? "no repository" : x.RepositoryArchived == true ? "archived" : "updated " + Fmt.Date(x.Updated))})")) +
                    (found.Count > 4 ? ", …" : "") + (gone == 0 ? ". None of their repositories is archived or gone; they are only dormant." : "."));
            }
            case "pkg-prerelease-share":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var read = p.Packages.Where(x => !x.IsContainer && x.Versions is { Read: > 0 }).ToList();
                if (read.Count == 0) return (SignalState.NotRead, "", "No version list of a non-container package was read (the versions of the first five packages are read)");
                var worst = read.MaxBy(x => x.Versions!.PreReleases / (double)x.Versions.Read)!;
                var v = worst.Versions!;
                var releases = v.Read - v.PreReleases;
                return Done(v.PreReleases >= 10 && v.PreReleases >= 10 * Math.Max(1, releases) ? SignalState.Bad : v.PreReleases * 2 > v.Read ? SignalState.Warn : SignalState.Clear,
                    $"{worst.Name}: {Fmt.N(v.PreReleases)} of the {Fmt.Count(v.Read, "version")} read are pre-releases (a suffix after the numbers).");
            }
            case "pkg-publish-frequency":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var read = p.Packages.Where(x => x.Versions is { Read: > 0 }).ToList();
                if (read.Count == 0) return (SignalState.NotRead, "", "No version list was read");
                var busiest = read.MaxBy(x => x.Versions!.Last30Days)!;
                var n = busiest.Versions!.Last30Days;
                var atLeast = busiest.Versions.Truncated && n == busiest.Versions.Read;
                return Done(n > 60 ? SignalState.Bad : n > 4 ? SignalState.Warn : SignalState.Clear,
                    $"{busiest.Name} ({busiest.Type}): {(atLeast ? "at least " : "")}{Fmt.Count(n, "version")} published in the last 30 days" +
                    (n > 60 ? ", several a day: every push or pull request seems to publish." : "."));
            }
            case "pkg-container-count":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var containers = p.Packages.Where(x => x.IsContainer).ToList();
                if (containers.Count == 0) return Done(SignalState.Clear, "No container packages.");
                return Done(SignalState.Warn, $"{Fmt.Count(containers.Count, "container package")} with {Fmt.Count(containers.Sum(x => x.VersionCount), "version")}. ghcr.io storage is free today; GitHub can change that with a month's notice.");
            }
            case "pkg-untagged-container-versions":
            {
                if (s.Packages is not { } p) return NoPackages(c);
                var read = p.Packages.Where(x => x.IsContainer && x.Versions is { Read: > 0 }).ToList();
                if (read.Count == 0) return p.Packages.Any(x => x.IsContainer)
                    ? (SignalState.NotRead, "", "No container's versions were read (the versions of the first five packages are read)")
                    : Done(SignalState.Clear, "No container packages.");
                var untagged = read.Sum(x => x.Versions!.Untagged);
                var all = read.Sum(x => x.Versions!.Read);
                return Done(untagged > all - untagged ? SignalState.Warn : SignalState.Clear,
                    $"{Fmt.N(untagged)} of the {Fmt.Count(all, "container version")} read carry no tag. Some are the platform or attestation children of a multi-platform image, and deleting those breaks the image.");
            }

            // ---- the cache ----
            case "cache-repo-size":
            {
                if (s.Cache is not { } cache) return NotReadFrom(s.Asks.FirstOrDefault(a => a.Key == "cache"), "This repository's Actions cache");
                var f = cache.LimitGb > 0 ? cache.Bytes / GiB / cache.LimitGb : 0;
                var billed = c.BillRead && c.Net("cache-storage") > 0;
                return Done(f > 0.9 ? billed ? SignalState.Bad : SignalState.Warn : SignalState.Clear,
                    $"{Fmt.Bytes(cache.Bytes)} of this repository's {cache.LimitGb.ToString("0.#", Inv)} GB cache ({Pct(f)})" +
                    (f > 0.9 ? billed ? ", and cache storage is being billed." : ": GitHub evicts the oldest entries from here, without billing." : "."));
            }
            case "cache-billed":
            {
                if (!c.BillRead) return NoBill(c);
                var gross = c.Gross("cache-storage");
                var net = c.Net("cache-storage");
                return Done(net > 0 ? SignalState.Bad : gross > 0 ? SignalState.Warn : SignalState.Clear,
                    net > 0 ? $"Actions cache storage billed so far: {UsageReading.Money(net)}." : gross > 0 ? $"Actions cache storage counted at {UsageReading.Money(gross)}, nothing billed yet." : "No Actions cache storage on the bill.");
            }

            // ---- compute ----
            case "compute-pace":
            {
                if (!c.BillRead) return NoBill(c);
                var gross = (double)c.Gross("actions-compute");
                if (gross <= 0) return Done(SignalState.Clear, "No Actions compute counted this month.");
                var m = c.M;
                var net = c.Net("actions-compute");
                var (state, against) = Judge(c.Compute, inc =>
                {
                    var u = gross / inc;
                    // GitHub counts free public-repository minutes in the gross total. Past the included amount with nothing
                    // billed, the difference is those free minutes: worth watching, as Plan health says, not over.
                    if (u >= 1) return net > 0 ? SignalState.Bad : SignalState.Warn;
                    if (m <= Analysis.PlanHealthRuleBook.PaceFromMonthGone || u <= Analysis.PlanHealthRuleBook.PaceFromUsed) return SignalState.Clear;
                    return u > m ? u - m > 0.10 ? SignalState.Bad : SignalState.Warn : SignalState.Clear;
                });
                var used = c.Compute.Exact is { } inc2 ? $" ({Pct(gross / inc2)} of it)" : "";
                return Done(state, $"{UsageReading.Money((decimal)gross)} of Actions compute used{used} with {Pct(m)} of the month gone; {against}. " +
                                   (net > 0 ? $"Billed so far: {UsageReading.Money(net)}." : "Nothing billed for it so far: GitHub counts free public-repository minutes in the same total, so past the included amount is not over by itself."));
            }
            case "compute-top-repo":
                // Projected to the month's end only where compute-pace projects: once enough of the month has gone and
                // enough is used. Early on the 1st one build would project far past any allowance; until then only what
                // was used is held against it.
                return ByRepository(c, "the Actions compute", ["actions-compute"], c.Compute,
                    (q, inc) => c.M > Analysis.PlanHealthRuleBook.PaceFromMonthGone && q / inc > Analysis.PlanHealthRuleBook.PaceFromUsed ? q / c.M : q,
                    q => UsageReading.Money((decimal)q));

            // ---- Git LFS ----
            case "lfs-usage-rows":
            {
                if (!c.BillRead) return NoBill(c);
                var gbh = c.Rows("lfs-storage").Sum(r => r.Quantity);
                var moved = c.Rows("lfs-bandwidth").Sum(r => r.Quantity);
                var net = c.Net("lfs-storage", "lfs-bandwidth");
                if (gbh <= 0 && moved <= 0 && net <= 0) return Done(SignalState.Clear, "No Git LFS storage or bandwidth counted this month.");
                var (ss, sa) = Judge(c.LfsStorage, inc => net > 0 || gbh / c.T > inc ? SignalState.Bad : gbh / c.G >= 0.9 * inc ? SignalState.Warn : SignalState.Clear);
                var pace = c.M > Analysis.PlanHealthRuleBook.PaceFromMonthGone ? moved / c.M : moved;
                var (bs, ba) = Judge(c.LfsBandwidth, inc => net > 0 || moved > inc ? SignalState.Bad : pace >= 0.9 * inc ? SignalState.Warn : SignalState.Clear);
                return Done((SignalState)Math.Min((int)ss, (int)bs),
                    $"Git LFS storage {Gb(gbh / c.G)} on average this month ({sa}); bandwidth {Gb(moved)} so far ({ba})." + (net > 0 ? $" Billed: {UsageReading.Money(net)}." : ""));
            }
            case "lfs-by-repo":
            {
                var storage = ByRepository(c, "the Git LFS storage", ["lfs-storage"], c.LfsStorage, (q, _) => q / c.T, q => Gb(q / c.G) + " on average");
                var bandwidth = ByRepository(c, "the Git LFS bandwidth", ["lfs-bandwidth"], c.LfsBandwidth, (q, _) => q, Gb);
                if (storage.Item1 == SignalState.NotRead) return storage;
                return Done((SignalState)Math.Min((int)storage.Item1, (int)bandwidth.Item1), storage.Item2 + " " + bandwidth.Item2);
            }

            // ---- the repository itself ----
            case "repo-disk-usage":
            {
                var gb = s.Facts.SizeKb / (1024.0 * 1024);
                return Done(gb > GitHubPlans.RepoStrongGb ? SignalState.Bad : gb > GitHubPlans.RepoIdealGb ? SignalState.Warn : SignalState.Clear,
                    $"This repository takes {Fmt.Bytes(s.Facts.SizeKb * 1024)} as GitHub counts it (refreshed from time to time); GitHub advises under {GitHubPlans.RepoIdealGb:0} GB, and under {GitHubPlans.RepoStrongGb:0} GB strongly.");
            }

            // ---- Packages data transfer ----
            case "transfer-accrued":
            {
                if (!c.BillRead) return NoBill(c);
                var used = c.Rows("packages-transfer").Sum(r => r.Quantity);
                var net = c.Net("packages-transfer");
                if (used <= 0 && net <= 0) return Done(SignalState.Clear, "No Packages data transfer counted this month.");
                var pace = c.M > Analysis.PlanHealthRuleBook.PaceFromMonthGone ? used / c.M : used;
                var (state, against) = Judge(c.Transfer, inc => net > 0 || used > inc ? SignalState.Bad : pace >= 0.9 * inc ? SignalState.Warn : SignalState.Clear);
                return Done(state, $"{Gb(used)} of private package downloads so far, about {Gb(pace)} by the month's end at this pace; {against}." + (net > 0 ? $" Billed: {UsageReading.Money(net)}." : ""));
            }
            case "transfer-by-repo":
                return ByRepository(c, "the Packages data transfer", ["packages-transfer"], c.Transfer, (q, _) => q, Gb);

            // ---- the bill ----
            case "billing-net-amount":
            {
                if (!c.BillRead) return NoBill(c);
                var billed = s.Billing!.Lines.Where(l => l.Net > 0).OrderByDescending(l => l.Net).ToList();
                return billed.Count == 0
                    ? Done(SignalState.Clear, "Nothing billed so far this month.")
                    : Done(SignalState.Warn, $"Billed so far: {UsageReading.Money(billed.Sum(l => l.Net))}, for {string.Join(", ", billed.Take(4).Select(l => $"{l.Sku} {UsageReading.Money(l.Net)}"))}.");
            }
        }
        return (SignalState.NotMeasured, "", null);
    }

    /// <summary>The three repositories with the most Packages storage this month, from the bill. Empty without it.</summary>
    private static List<string> TopPackagesRepositories(Context c) =>
        c.Rows("packages-storage").Where(r => r.Repository is not null && r.Quantity > 0)
            .GroupBy(r => r.Repository!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Sum(r => r.Quantity)).Take(3).Select(g => g.Key).ToList();

    /// <summary>A tone's word for a signal, for the page and the record.</summary>
    public static string Word(SignalState state) => state switch
    {
        SignalState.Bad => "bad",
        SignalState.Warn => "warn",
        SignalState.Clear => "clear",
        SignalState.NotRead => "not read",
        _ => "not measured here",
    };
}

/// <summary>One resolution as the page renders it (Views/Usage/_Resolution.cshtml): on the look page with its commands filled in, on the lexicon's page as written.</summary>
/// <param name="Anchor">The element id, unique on the page.</param>
/// <param name="Rank">Its place in the problem's list, best first; 0 where it stands alone.</param>
/// <param name="ShowFillIn">List the placeholders left to fill in under each command.</param>
public sealed record ResolutionView(LexiconResolution Resolution, IReadOnlyList<FilledCommand> Commands, IReadOnlyList<LexiconSource> Sources,
    string Anchor, int Rank, bool Fits, string? Applies, IReadOnlyDictionary<string, string> Placeholders, bool ShowFillIn)
{
    public static (string Css, string Text) Impact(string v) => (v switch { "high" => "good", "medium" => "fair", _ => "" }, $"Impact {v}");
    public static (string Css, string Text) Effort(string v) => (v switch { "low" => "good", "medium" => "fair", _ => "warn" }, $"Effort {v}");
    public static (string Css, string Text) Risk(string v) => (v switch { "low" => "good", "medium" => "warn", _ => "bad" }, $"Risk {v}");
    public static (string Css, string Text) Reversible(string v) => v switch
    {
        "yes" => ("good", "Reversible"),
        "30-days" => ("fair", "Reversible within 30 days"),
        _ => ("bad", "Not reversible"),
    };

    /// <summary>
    /// The reversibility shown for a resolution, given whether any of its commands deletes. The lexicon's "yes" speaks for
    /// the change as a whole; beside a step that deletes (a purge, an expiry, a hand-off deleted after use) a green
    /// "Reversible" would read as safe, so it says that some steps cannot be undone.
    /// </summary>
    public static (string Css, string Text) Reversible(string v, bool deletes) =>
        deletes && v == "yes" ? ("bad", "Some steps cannot be undone") : Reversible(v);
}
