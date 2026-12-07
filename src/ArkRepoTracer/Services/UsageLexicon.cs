using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace ArkRepoTracer.Services;

// The usage lexicon's shape, as the file writes it. Property names follow the file through the snake_case policy:
// HowGithubCounts reads "how_github_counts", AppliesTo reads "applies_to".

public sealed class LexiconSource
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";
}

public sealed class LexiconTerm
{
    public string Id { get; init; } = "";
    public string Term { get; init; } = "";
    public string Means { get; init; } = "";
    public IReadOnlyList<string> Sources { get; init; } = [];
}

/// <summary>Something that can be measured to tell whether a problem is there, with the lexicon's thresholds in words.</summary>
/// <param name="Needs">none · repo · user · read:packages · plan:read: the access GitHub asks for the facts it reads.</param>
public sealed class LexiconSignal
{
    public string Id { get; init; } = "";
    public string What { get; init; } = "";
    public string Measure { get; init; } = "";
    public string Warn { get; init; } = "";
    public string Bad { get; init; } = "";
    public string Needs { get; init; } = "";
}

public sealed class LexiconCause
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    /// <summary>The signal that points at this cause, or null when nothing measurable does.</summary>
    public string? Signal { get; init; }
}

public sealed class LexiconProblem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string Area { get; init; } = "";
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> HowGithubCounts { get; init; } = [];
    public IReadOnlyList<string> Symptoms { get; init; } = [];
    public IReadOnlyList<LexiconSignal> Signals { get; init; } = [];
    public IReadOnlyList<LexiconCause> Causes { get; init; } = [];
    /// <summary>Resolution ids, best first.</summary>
    public IReadOnlyList<string> Resolutions { get; init; } = [];
    public IReadOnlyList<string> Related { get; init; } = [];
}

public sealed class LexiconCommand
{
    public string Label { get; init; } = "";
    public string Shell { get; init; } = "";
    public string Code { get; init; } = "";
}

public sealed class LexiconResolution
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    /// <summary>Cause ids this resolution deals with.</summary>
    public IReadOnlyList<string> Fixes { get; init; } = [];
    public IReadOnlyList<string> AppliesTo { get; init; } = [];
    public string Impact { get; init; } = "";
    public string Effort { get; init; } = "";
    public string Risk { get; init; } = "";
    /// <summary>yes · 30-days · no</summary>
    public string Reversible { get; init; } = "";
    public IReadOnlyList<string> Needs { get; init; } = [];
    public string When { get; init; } = "";
    public IReadOnlyList<string> Steps { get; init; } = [];
    public IReadOnlyList<LexiconCommand> Commands { get; init; } = [];
    public IReadOnlyList<string> Caveats { get; init; } = [];
    public IReadOnlyList<string> Sources { get; init; } = [];
}

/// <summary>One step of a recommendation: what to do and how, in plain words, and the resolution that has the rest.</summary>
public sealed class LexiconStep
{
    /// <summary>What to do, as a short instruction.</summary>
    public string Do { get; init; } = "";
    /// <summary>How, in plain words: where to click first, and what to know before doing it.</summary>
    public string How { get; init; } = "";
    /// <summary>The resolution with the full steps, commands and caveats.</summary>
    public string Resolution { get; init; } = "";
    /// <summary>When the step applies: a key of <see cref="UsageLexicon.StepWhen"/>.</summary>
    public string When { get; init; } = "";
}

/// <summary>
/// What to do first about one problem, in plain words: the few resolutions that matter most, in order, with what to
/// expect after. Picked by which half of a shared meter is larger (<see cref="For"/>).
/// </summary>
public sealed class LexiconRecommendation
{
    public string Id { get; init; } = "";
    public string Problem { get; init; } = "";
    /// <summary>A key of <see cref="UsageLexicon.RecommendationFor"/>.</summary>
    public string For { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>Why it happens, in plain words.</summary>
    public string Why { get; init; } = "";
    public IReadOnlyList<LexiconStep> Steps { get; init; } = [];
    /// <summary>What happens after, and how long it takes.</summary>
    public string Expect { get; init; } = "";
    public IReadOnlyList<string> Sources { get; init; } = [];
}

/// <summary>
/// A value a recommendation's words may carry, written <c>{id}</c> in its title, why, steps and expect: filled in from
/// what a look measured, so the advice names the repository, the artifact, the package and the dates of this account.
/// Where a look does not know it, the words read <see cref="Otherwise"/> instead, so the sentence stays whole.
/// </summary>
public sealed class LexiconVariable
{
    public string Id { get; init; } = "";
    /// <summary>What it stands for, with an example of a value.</summary>
    public string Means { get; init; } = "";
    /// <summary>The words used when a look does not know it. They must read true whatever the look found, none included.</summary>
    public string Otherwise { get; init; } = "";
    /// <summary>none · repo · user · read:packages · plan:read: the access a look needs to know it.</summary>
    public string Needs { get; init; } = "";
}

public sealed class LexiconDocument
{
    public string Name { get; init; } = "";
    public int Version { get; init; }
    public string Checked { get; init; } = "";
    public string About { get; init; } = "";
    /// <summary>"{owner}" → what it stands for. The only placeholders a command may use.</summary>
    public IReadOnlyDictionary<string, string> Placeholders { get; init; } = new Dictionary<string, string>();
    /// <summary>The only variables a recommendation's words may use (see <see cref="LexiconVariable"/>).</summary>
    public IReadOnlyList<LexiconVariable> Variables { get; init; } = [];
    public IReadOnlyList<LexiconSource> Sources { get; init; } = [];
    public IReadOnlyList<LexiconTerm> Terms { get; init; } = [];
    public IReadOnlyList<LexiconProblem> Problems { get; init; } = [];
    public IReadOnlyList<LexiconResolution> Resolutions { get; init; } = [];
    public IReadOnlyList<LexiconRecommendation> Recommendations { get; init; } = [];
}

/// <summary>
/// The GitHub usage lexicon the app ships (Lexicon/github-usage-lexicon.json, embedded in the assembly): problems,
/// how to recognise them, their causes, every resolution with its commands, and for some problems a recommendation in
/// plain words (the few resolutions to do first, in order, and what to expect). It is generic knowledge about GitHub,
/// with no account in it, read once when the app starts and checked for integrity: unique ids, every reference
/// resolving, every placeholder a command uses declared. A file that fails the check logs one warning and the findings
/// are left out; the app runs on regardless.
/// </summary>
public sealed partial class UsageLexicon
{
    public const string ResourceName = "ArkRepoTracer.Lexicon.github-usage-lexicon.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
    };

    /// <summary>The file as shipped, byte for byte, for <c>/method/usage-lexicon.json</c>. Empty when it is missing.</summary>
    public byte[] Raw { get; }

    /// <summary>The lexicon, when it could be read. Present even when the integrity check failed, so the page can show it.</summary>
    public LexiconDocument? Document { get; }

    /// <summary>What the integrity check found wrong. Empty for a sound file.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>Whether findings may be drawn from it.</summary>
    public bool IsValid => Document is not null && Errors.Count == 0;

    public IReadOnlyDictionary<string, LexiconProblem> Problems { get; } = new Dictionary<string, LexiconProblem>();
    public IReadOnlyDictionary<string, LexiconResolution> Resolutions { get; } = new Dictionary<string, LexiconResolution>();
    public IReadOnlyDictionary<string, LexiconSource> Sources { get; } = new Dictionary<string, LexiconSource>();
    /// <summary>The variables a recommendation's words may use, by id (without braces).</summary>
    public IReadOnlyDictionary<string, LexiconVariable> Variables { get; } = new Dictionary<string, LexiconVariable>();

    /// <summary>The recommendations of each problem, in the file's order.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<LexiconRecommendation>> Recommendations { get; } = new Dictionary<string, IReadOnlyList<LexiconRecommendation>>();

    /// <summary>The recommendations for a problem, in the file's order; none when it has none.</summary>
    public IReadOnlyList<LexiconRecommendation> RecommendationsFor(string problem) => Recommendations.TryGetValue(problem, out var list) ? list : [];

    /// <summary>Which recommendation of a problem applies, by which half of the shared storage meter is larger, in words.</summary>
    public static readonly IReadOnlyDictionary<string, string> RecommendationFor = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["any"] = "whatever the cause",
        ["artifacts"] = "when Actions artifacts are the larger half of the storage",
        ["packages"] = "when private packages are the larger half of the storage",
    };

    /// <summary>When a step of a recommendation applies, in words. The app tells each from what a look measured.</summary>
    public static readonly IReadOnlyDictionary<string, string> StepWhen = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["always"] = "always",
        ["month-over"] = "only when this month already counts more than the plan includes for the whole month",
        ["public-repo-packages"] = "only when a private package belongs to a public repository",
        ["retention-setting-long"] = $"unless the repository with the most artifact storage was read to keep new artifacts {RetentionShortDays} days or less",
        ["retention-in-force-long"] = $"unless the newest artifacts of the repository with the most artifact storage were read to be kept {RetentionShortDays} days or less",
    };

    /// <summary>A retention this short is short already: the lexicon's art-retention-days warns above it.</summary>
    public const int RetentionShortDays = 14;

    /// <summary>
    /// A recommendation's text as HTML: encoded, with what it writes between backticks (a setting to type, a line to
    /// paste) shown as code. The integrity check makes sure the backticks pair up. With <paramref name="words"/>, each
    /// variable is filled in from the look, or reads the lexicon's own words for it; without, it stays as written.
    /// </summary>
    public static IHtmlContent Inline(string text, AdviceText? words = null)
    {
        var parts = text.Split('`');
        var html = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var code = i % 2 == 1;
            var body = words is null ? HtmlEncoder.Default.Encode(parts[i]) : words.Html(parts[i], code);
            html.Append(code ? $"<code>{body}</code>" : body);
        }
        return new HtmlString(html.ToString());
    }

    public UsageLexicon(ILogger<UsageLexicon> log) : this(ReadEmbedded(), log) { }

    /// <summary>A lexicon from given bytes: for the tests, which check a broken file is caught and never stops anything.</summary>
    internal UsageLexicon(byte[]? raw, ILogger log)
    {
        Raw = raw ?? [];
        LexiconDocument? doc = null;
        IReadOnlyList<string> errors;
        try
        {
            errors = raw is null ? ["the lexicon is not in the assembly"] : Check(raw, out doc);
        }
        catch (Exception ex)
        {
            // Never stop the app over the lexicon. The type only: the message is not needed to fix the file.
            errors = [$"the lexicon could not be read ({ex.GetType().Name})"];
            doc = null;
        }
        Document = doc;
        Errors = errors;
        if (doc is not null)
        {
            Problems = doc.Problems.Where(p => p.Id.Length > 0).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
            Resolutions = doc.Resolutions.Where(r => r.Id.Length > 0).GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
            Sources = doc.Sources.Where(s => s.Id.Length > 0).GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
            Variables = doc.Variables.Where(v => v.Id.Length > 0).GroupBy(v => v.Id).ToDictionary(g => g.Key, g => g.First());
            Recommendations = doc.Recommendations.Where(r => r.Problem.Length > 0).GroupBy(r => r.Problem)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<LexiconRecommendation>)g.ToList());
        }
        if (errors.Count > 0)
            log.LogWarning("The usage lexicon failed its integrity check ({Count} problems, the first: {First}). Findings are left out until it is fixed.",
                errors.Count, errors[0]);
    }

    /// <summary>The lexicon embedded in this assembly, or null when the build left it out.</summary>
    public static byte[]? ReadEmbedded()
    {
        using var stream = typeof(UsageLexicon).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return null;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    // ---------- the integrity check ----------

    private static readonly string[] TermKeys = ["id", "term", "means", "sources"];
    private static readonly string[] ProblemKeys = ["id", "title", "aliases", "area", "summary", "how_github_counts", "symptoms", "signals", "causes", "resolutions", "related"];
    private static readonly string[] SignalKeys = ["id", "what", "measure", "warn", "bad", "needs"];
    private static readonly string[] CauseKeys = ["id", "title", "detail", "signal"];
    private static readonly string[] ResolutionKeys = ["id", "title", "summary", "fixes", "applies_to", "impact", "effort", "risk", "reversible", "needs", "when", "steps", "commands", "caveats", "sources"];
    private static readonly string[] CommandKeys = ["label", "shell", "code"];
    private static readonly string[] RecommendationKeys = ["id", "problem", "for", "title", "why", "steps", "expect", "sources"];
    private static readonly string[] StepKeys = ["do", "how", "resolution", "when"];
    private static readonly string[] VariableKeys = ["id", "means", "otherwise", "needs"];
    private static readonly string[] RootKeys = ["name", "version", "checked", "about", "placeholders", "variables", "sources", "terms", "problems", "resolutions", "recommendations"];

    public static readonly IReadOnlySet<string> Areas = new HashSet<string> { "packages", "actions", "lfs", "repository", "billing" };
    public static readonly IReadOnlySet<string> SignalNeeds = new HashSet<string> { "none", "read:packages", "user", "plan:read", "repo" };
    public static readonly IReadOnlySet<string> PackageTypes = new HashSet<string> { "container", "npm", "maven", "nuget", "rubygems", "docker" };
    private static readonly HashSet<string> Applies = ["container", "npm", "maven", "nuget", "rubygems", "docker", "any"];
    private static readonly HashSet<string> Impacts = ["high", "medium", "low"];
    private static readonly HashSet<string> Levels = ["low", "medium", "high"];
    private static readonly HashSet<string> Reversibles = ["yes", "30-days", "no"];
    private static readonly HashSet<string> Shells = ["bash", "yaml", "powershell"];

    // Words that look like an id but are something else (a file name, a field of GitHub's answers).
    private static readonly HashSet<string> NotIds = ["packages.json", "repository.size", "repository.private", "repository.archived", "repository.full_name"];

    // Wording the research left behind and the final file must not carry.
    private static readonly string[] Stale =
    [
        "the two docs disagree", "never answered", "(unresolved)", "documented as public preview", "lfs.confirm-in-github-docs",
        "answer 404, not 403", "lists no LFS product id", "@v4\n        with:\n          name: build-output", "actions:read",
    ];

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")] private static partial Regex Kebab();
    [GeneratedRegex(@"^[a-z0-9]+(\.[a-z0-9]+(-[a-z0-9]+)*)+$")] private static partial Regex Dotted();
    [GeneratedRegex(@"\{[a-z_]+\}")] public static partial Regex Placeholder();
    /// <summary>A variable in a recommendation's words: <c>{top_artifact_repo}</c>. The group is its id.</summary>
    [GeneratedRegex(@"\{([a-z][a-z0-9_]*)\}")] public static partial Regex Variable();
    [GeneratedRegex(@"^[a-z][a-z0-9]*(_[a-z0-9]+)*$")] private static partial Regex Snake();
    [GeneratedRegex(@"/packages/(\{package_type\}|container)/\{package\}")] private static partial Regex RawPackageInRest();
    [GeneratedRegex(@"gh[pousr]_[A-Za-z0-9]{10,}|github_pat_")] private static partial Regex TokenLike();

    /// <summary>
    /// Whether a command deletes or rewrites something that may not come back: an uncommented DELETE, a lifecycle or
    /// purge policy, a cache delete, a history rewrite or a mirror push. The lexicon labels each one DESTRUCTIVE.
    /// </summary>
    public static bool DestructiveCode(string code) =>
        code.Contains("-X DELETE", StringComparison.Ordinal) &&
        !code.Split('\n').Where(l => l.Contains("-X DELETE", StringComparison.Ordinal)).All(l => l.TrimStart().StartsWith('#'))
        || code.Contains("put-lifecycle-policy", StringComparison.Ordinal) || code.Contains("az acr task create", StringComparison.Ordinal)
        || code.Contains("cache delete", StringComparison.Ordinal) || code.Contains("push --mirror", StringComparison.Ordinal)
        || code.Contains("filter-repo", StringComparison.Ordinal);

    /// <summary>
    /// Reads and checks a lexicon file: the same checks as the research's own validator. Returns what is wrong, and the
    /// document when it could be read at all.
    /// </summary>
    public static IReadOnlyList<string> Check(byte[] raw, out LexiconDocument? document)
    {
        var errors = new List<string>();
        document = null;
        JsonDocument json;
        try { json = JsonDocument.Parse(raw); }
        catch (JsonException ex) { errors.Add($"not JSON: {ex.Message}"); return errors; }
        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { errors.Add("the root is not an object"); return errors; }
            foreach (var key in RootKeys.Where(k => !root.TryGetProperty(k, out _))) errors.Add($"missing {key}");
            if (errors.Count > 0) return errors;
            try { document = root.Deserialize<LexiconDocument>(Options); }
            catch (JsonException ex) { errors.Add($"not in the lexicon's shape: {ex.Message}"); return errors; }
            if (document is null) { errors.Add("empty"); return errors; }

            Shapes(root, errors);
            References(document, errors);
            Commands(document, errors);
            VariableUse(document, errors);
            TextReferences(root, document, errors);
        }

        var text = System.Text.Encoding.UTF8.GetString(raw);
        if (TokenLike().IsMatch(text)) errors.Add("a token-shaped value is in the file");
        var unescaped = text.Replace("\\n", "\n");
        foreach (var stale in Stale.Where(s => text.Contains(s, StringComparison.Ordinal) || unescaped.Contains(s, StringComparison.Ordinal)))
            errors.Add($"stale text still present: {stale}");
        return errors;
    }

    /// <summary>Every term, problem, signal, cause, resolution and command has exactly the lexicon's keys, in its order.</summary>
    private static void Shapes(JsonElement root, List<string> errors)
    {
        static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
        static string Id(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString()! : "?";
        void Keys(JsonElement e, string[] keys, string what)
        {
            var seen = e.ValueKind == JsonValueKind.Object ? e.EnumerateObject().Select(p => p.Name).ToArray() : [];
            if (!seen.SequenceEqual(keys)) errors.Add($"{what} {Id(e)} keys {string.Join(",", seen)}");
        }

        foreach (var s in Items(root, "sources"))
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("id", out _) || !s.TryGetProperty("title", out _) || !s.TryGetProperty("url", out _))
                errors.Add($"source {Id(s)} lacks id, title or url");
        foreach (var t in Items(root, "terms")) Keys(t, TermKeys, "term");
        foreach (var p in Items(root, "problems"))
        {
            Keys(p, ProblemKeys, "problem");
            foreach (var s in Items(p, "signals")) Keys(s, SignalKeys, "signal");
            foreach (var c in Items(p, "causes")) Keys(c, CauseKeys, "cause");
        }
        foreach (var r in Items(root, "resolutions"))
        {
            Keys(r, ResolutionKeys, "resolution");
            foreach (var c in Items(r, "commands")) Keys(c, CommandKeys, $"{Id(r)} command");
        }
        foreach (var r in Items(root, "recommendations"))
        {
            Keys(r, RecommendationKeys, "recommendation");
            foreach (var s in Items(r, "steps")) Keys(s, StepKeys, $"{Id(r)} step");
        }
        foreach (var v in Items(root, "variables")) Keys(v, VariableKeys, "variable");
    }

    private static void References(LexiconDocument lex, List<string> errors)
    {
        var sourceIds = lex.Sources.Select(s => s.Id).ToList();
        var termIds = lex.Terms.Select(t => t.Id).ToList();
        var problemIds = lex.Problems.Select(p => p.Id).ToList();
        var resolutionIds = lex.Resolutions.Select(r => r.Id).ToList();
        var signalIds = lex.Problems.SelectMany(p => p.Signals).Select(s => s.Id).ToList();
        var causeIds = lex.Problems.SelectMany(p => p.Causes).Select(c => c.Id).ToList();
        var recommendationIds = lex.Recommendations.Select(r => r.Id).ToList();

        var all = sourceIds.Concat(termIds).Concat(problemIds).Concat(resolutionIds).Concat(signalIds).Concat(causeIds).Concat(recommendationIds).ToList();
        var dupes = all.GroupBy(i => i, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).Order(StringComparer.Ordinal).ToList();
        if (dupes.Count > 0) errors.Add($"duplicate ids: {string.Join(", ", dupes)}");
        if (lex.Sources.Select(s => s.Url).Distinct(StringComparer.Ordinal).Count() != lex.Sources.Count) errors.Add("duplicate source urls");
        // Every source is a link on the page: an https address and nothing else.
        foreach (var s in lex.Sources.Where(s => !Uri.TryCreate(s.Url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps))
            errors.Add($"source {s.Id}: not an https address");

        foreach (var id in sourceIds.Concat(termIds).Concat(signalIds).Concat(causeIds).Where(i => !Kebab().IsMatch(i))) errors.Add($"not kebab: {id}");
        foreach (var id in problemIds.Concat(resolutionIds).Concat(recommendationIds).Where(i => !Dotted().IsMatch(i))) errors.Add($"not dotted: {id}");

        var sources = sourceIds.ToHashSet(StringComparer.Ordinal);
        var resolutions = resolutionIds.ToHashSet(StringComparer.Ordinal);
        var problems = problemIds.ToHashSet(StringComparer.Ordinal);
        foreach (var t in lex.Terms)
            foreach (var s in t.Sources.Where(s => !sources.Contains(s))) errors.Add($"term {t.Id} -> unknown source {s}");

        foreach (var p in lex.Problems)
        {
            if (p.Aliases.Count == 0 || p.Aliases.Distinct(StringComparer.Ordinal).Count() != p.Aliases.Count) errors.Add($"problem {p.Id} aliases empty or repeated");
            if (!Areas.Contains(p.Area)) errors.Add($"{p.Id} bad area");
            var signals = p.Signals.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var s in p.Signals.Where(s => !SignalNeeds.Contains(s.Needs))) errors.Add($"{s.Id} bad needs {s.Needs}");
            foreach (var c in p.Causes.Where(c => c.Signal is not null && !signals.Contains(c.Signal))) errors.Add($"cause {c.Id} -> signal {c.Signal} not in {p.Id}");
            foreach (var r in p.Resolutions.Where(r => !resolutions.Contains(r))) errors.Add($"{p.Id} -> unknown resolution {r}");
            if (p.Resolutions.Distinct(StringComparer.Ordinal).Count() != p.Resolutions.Count) errors.Add($"{p.Id} repeats a resolution");
            foreach (var r in p.Related.Where(r => !problems.Contains(r) || r == p.Id)) errors.Add($"{p.Id} -> bad related {r}");
        }

        var referenced = lex.Problems.SelectMany(p => p.Resolutions).ToHashSet(StringComparer.Ordinal);
        foreach (var r in resolutionIds.Where(r => !referenced.Contains(r))) errors.Add($"resolution {r} not used by any problem");

        var causeProblem = new Dictionary<string, LexiconProblem>(StringComparer.Ordinal);
        foreach (var p in lex.Problems) foreach (var c in p.Causes) causeProblem.TryAdd(c.Id, p);
        var causes = causeIds.ToHashSet(StringComparer.Ordinal);
        foreach (var r in lex.Resolutions)
        {
            foreach (var f in r.Fixes)
            {
                if (!causes.Contains(f)) errors.Add($"{r.Id} fixes unknown cause {f}");
                else if (!causeProblem[f].Resolutions.Contains(r.Id)) errors.Add($"{r.Id} fixes {f} but is missing from {causeProblem[f].Id}");
            }
            foreach (var a in r.AppliesTo.Where(a => !Applies.Contains(a))) errors.Add($"{r.Id} bad applies_to {a}");
            if (!Impacts.Contains(r.Impact)) errors.Add($"{r.Id} impact");
            if (!Levels.Contains(r.Effort)) errors.Add($"{r.Id} effort");
            if (!Levels.Contains(r.Risk)) errors.Add($"{r.Id} risk");
            if (!Reversibles.Contains(r.Reversible)) errors.Add($"{r.Id} reversible");
            if (r.Sources.Count == 0) errors.Add($"{r.Id} has no sources");
            if (r.Sources.Distinct(StringComparer.Ordinal).Count() != r.Sources.Count) errors.Add($"{r.Id} repeats a source");
            foreach (var s in r.Sources.Where(s => !sources.Contains(s))) errors.Add($"{r.Id} -> unknown source {s}");
        }

        // A recommendation picks a few of the resolutions, in order, for one problem and one half of the meter.
        foreach (var r in lex.Recommendations)
        {
            if (!problems.Contains(r.Problem)) errors.Add($"{r.Id} -> unknown problem {r.Problem}");
            if (!RecommendationFor.ContainsKey(r.For)) errors.Add($"{r.Id} bad for {r.For}");
            if (r.Title.Length == 0 || r.Why.Length == 0 || r.Expect.Length == 0) errors.Add($"{r.Id} lacks a title, why or expect");
            if (r.Steps.Count == 0) errors.Add($"{r.Id} has no steps");
            if (!r.Steps.Any(s => s.When == "always")) errors.Add($"{r.Id} has no step that always applies");
            foreach (var s in r.Steps)
            {
                if (s.Do.Length == 0 || s.How.Length == 0) errors.Add($"{r.Id} step lacks do or how");
                if (!resolutions.Contains(s.Resolution)) errors.Add($"{r.Id} step -> unknown resolution {s.Resolution}");
                if (!StepWhen.ContainsKey(s.When)) errors.Add($"{r.Id} step bad when {s.When}");
            }
            if (r.Steps.Select(s => s.Resolution).Distinct(StringComparer.Ordinal).Count() != r.Steps.Count) errors.Add($"{r.Id} repeats a resolution");
            // Code is marked with backticks (see Inline): an odd number leaves the rest of the text shown as code.
            foreach (var text in new[] { r.Title, r.Why, r.Expect }.Concat(r.Steps.SelectMany(s => new[] { s.Do, s.How })).Where(t => t.Count(ch => ch == '`') % 2 != 0))
                errors.Add($"{r.Id}: unpaired backtick in \"{(text.Length > 40 ? text[..40] + "…" : text)}\"");
            if (r.Sources.Count == 0) errors.Add($"{r.Id} has no sources");
            if (r.Sources.Distinct(StringComparer.Ordinal).Count() != r.Sources.Count) errors.Add($"{r.Id} repeats a source");
            foreach (var s in r.Sources.Where(s => !sources.Contains(s))) errors.Add($"{r.Id} -> unknown source {s}");
        }
        // One recommendation per problem and half, so the app never has two to choose between.
        foreach (var g in lex.Recommendations.GroupBy(r => (r.Problem, r.For)).Where(g => g.Count() > 1))
            errors.Add($"more than one recommendation for {g.Key.Problem} ({g.Key.For})");
    }

    private static void Commands(LexiconDocument lex, List<string> errors)
    {
        var declared = lex.Placeholders.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var r in lex.Resolutions)
        {
            var warned = r.Caveats.Any(c => c.Contains("DESTRUCTIVE", StringComparison.Ordinal));
            foreach (var c in r.Commands)
            {
                if (!Shells.Contains(c.Shell)) errors.Add($"{r.Id} bad shell");
                foreach (Match m in Placeholder().Matches(c.Code))
                    if (!declared.Contains(m.Value)) errors.Add($"{r.Id} unknown placeholder {m.Value}");
                if (RawPackageInRest().IsMatch(c.Code)) errors.Add($"{r.Id} REST path uses raw {{package}}: {c.Label}");
                foreach (var line in c.Code.Split('\n').Where(l => l.Contains("{package_api}", StringComparison.Ordinal)))
                    if (!line.Contains("/packages/", StringComparison.Ordinal)) errors.Add($"{r.Id} {{package_api}} outside a REST packages path: {line.Trim()}");
                if (c.Code.Contains("744", StringComparison.Ordinal)) errors.Add($"{r.Id} command still hard-codes 744: {c.Label}");
                if (DestructiveCode(c.Code) && !c.Label.StartsWith("DESTRUCTIVE", StringComparison.Ordinal))
                    errors.Add($"{r.Id} destructive command without DESTRUCTIVE label: {c.Label}");
                if ((c.Code.Contains("DELETE", StringComparison.Ordinal) || c.Label.Contains("delete", StringComparison.OrdinalIgnoreCase) ||
                     c.Label.StartsWith("DESTRUCTIVE", StringComparison.Ordinal)) && !warned)
                    errors.Add($"{r.Id} deletes without a DESTRUCTIVE caveat");
            }
        }
    }

    /// <summary>The words of a recommendation a variable may stand in: its title, why and expect, and each step's do and how.</summary>
    public static IEnumerable<string> Texts(LexiconRecommendation r) =>
        new[] { r.Title, r.Why, r.Expect }.Concat(r.Steps.SelectMany(s => new[] { s.Do, s.How }));

    /// <summary>
    /// Every variable is well formed and one the app knows how to fill (<see cref="UsageVariables.Known"/>), and its
    /// otherwise wording is plain words. Every variable a recommendation's words use is declared, and no other brace is
    /// left in them, so nothing half-written ever reaches a page.
    /// </summary>
    private static void VariableUse(LexiconDocument lex, List<string> errors)
    {
        foreach (var v in lex.Variables)
        {
            if (!Snake().IsMatch(v.Id)) errors.Add($"variable {v.Id}: not snake_case");
            if (v.Means.Length == 0 || v.Otherwise.Length == 0) errors.Add($"variable {v.Id} lacks means or otherwise");
            if (v.Otherwise.IndexOfAny(['{', '}', '`']) >= 0) errors.Add($"variable {v.Id}: otherwise is not plain words");
            if (!SignalNeeds.Contains(v.Needs)) errors.Add($"variable {v.Id} bad needs {v.Needs}");
            if (!UsageVariables.Known.Contains(v.Id)) errors.Add($"variable {v.Id} is not one the app fills");
        }
        foreach (var g in lex.Variables.GroupBy(v => v.Id, StringComparer.Ordinal).Where(g => g.Count() > 1)) errors.Add($"duplicate variable {g.Key}");
        var declared = lex.Variables.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var r in lex.Recommendations)
            foreach (var text in Texts(r))
            {
                foreach (Match m in Variable().Matches(text))
                    if (!declared.Contains(m.Groups[1].Value)) errors.Add($"{r.Id} uses undeclared variable {m.Value}");
                if (Variable().Replace(text, "").IndexOfAny(['{', '}']) >= 0)
                    errors.Add($"{r.Id}: a brace that is not a variable in \"{(text.Length > 40 ? text[..40] + "…" : text)}\"");
            }
    }

    /// <summary>Wherever the text names a problem or a resolution by its id, that id exists.</summary>
    private static void TextReferences(JsonElement root, LexiconDocument lex, List<string> errors)
    {
        var known = lex.Problems.Select(p => p.Id).Concat(lex.Resolutions.Select(r => r.Id)).Concat(lex.Recommendations.Select(r => r.Id)).ToHashSet(StringComparer.Ordinal);
        var prefixes = known.Select(i => i.Split('.')[0]).Distinct().Order(StringComparer.Ordinal).Select(Regex.Escape).ToList();
        if (prefixes.Count == 0) return;
        var reference = new Regex(@"\b(?:" + string.Join("|", prefixes) + @")\.[a-z0-9]+(?:[.-][a-z0-9]+)*\b", RegexOptions.CultureInvariant);

        void Walk(JsonElement e, string where)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                        if (p.Name is not ("code" or "id")) Walk(p.Value, $"{where}.{p.Name}");
                    break;
                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in e.EnumerateArray()) Walk(item, $"{where}[{i++}]");
                    break;
                case JsonValueKind.String:
                    foreach (Match m in reference.Matches(e.GetString()!))
                        if (!known.Contains(m.Value) && !NotIds.Contains(m.Value)) errors.Add($"text reference to unknown id '{m.Value}' at {where}");
                    break;
            }
        }
        foreach (var key in new[] { "about", "terms", "problems", "resolutions", "recommendations" })
            if (root.TryGetProperty(key, out var part)) Walk(part, "lex." + key);
    }
}
