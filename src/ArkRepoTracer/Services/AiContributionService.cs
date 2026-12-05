using System.Text.RegularExpressions;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

// =====================================================================================================================
//  AI CONTRIBUTION: HOW THE DECISION IS MADE
//
//  This one file answers three questions about a repository, and holds every rule and number behind the answers:
//
//    1. Did an AI agent contribute?      A commit counts only when it DECLARES an agent (the rule book, part 1).
//    2. How much of the code is AI's?    Three shares, each with its formula written out (part 3).
//    3. Which agents, and since when?    Read from the same rules.
//
//  The principle: evidence, never inference. A commit is "AI-declared" when git itself says so:
//    - its author or committer is an agent's own account                                   (signal: Author)
//    - a trailer at the end of its message names an agent, e.g. Co-authored-by             (signal: Trailer)
//    - its message carries an agent's own marker, e.g. "Generated with Claude Code"        (signal: Message)
//  Agent files in the tree (CLAUDE.md, AGENTS.md, .cursor/) are reported as set-up            (signal: Tooling)
//  and never make a commit count.
//
//  Nothing is guessed from coding style, commit size, wording or timing. Those guesses are wrong often enough to
//  accuse people without evidence, so they are not made. The price is that every figure is a FLOOR: completions
//  accepted in an editor, answers pasted from a chat, and agents whose trailers were switched off leave no trace.
//
//  To change what counts, edit the rule book below and raise RuleBookVersion. Each rule is one line: an id that is
//  shown in the report beside every commit it matched, the agent, the pattern, and the reason in plain words.
//  A rule may only match something a person would not have by accident: an agent's e-mail address, its bot account,
//  or a distinctive product name. "Devin", "Jules" and "Claude" are also people's names, so those agents are matched
//  by address or account only.
// =====================================================================================================================

/// <summary>Where the evidence was found. Ordered from strongest to weakest; Tooling never attributes a commit.</summary>
public enum AiSignal { Author, Trailer, Message, Tooling }

/// <summary>One line of the rule book.</summary>
/// <param name="Id">Shown in the report beside whatever the rule matched, so any figure can be traced to its rule.</param>
/// <param name="Pattern">A regular expression, case-insensitive. Author and Trailer rules read "Name &lt;e-mail&gt;"; Message rules read the whole message; Tooling rules read a file path.</param>
/// <param name="Because">Why a match is evidence, in plain words.</param>
/// <param name="Kind">Tooling rules only: instructions | settings | workflow | local.</param>
/// <param name="OwnAccount">Author rules only: the agent commits under an account of its own, so that account is not counted as a person.</param>
public sealed record AiRule(string Id, AiSignal Signal, string Agent, string Vendor, string Pattern, string Because, string Kind = "", bool OwnAccount = false)
{
    // NonBacktracking: commit messages and paths come from the repository, so matching must stay linear whatever they hold.
    internal Regex Regex { get; } = new(Pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | (Signal == AiSignal.Message ? RegexOptions.Multiline : RegexOptions.None));
}

/// <summary>The verdict on one commit: which agent it declares, and the rule that says so.</summary>
/// <param name="Variant">The name the trailer used when it says more than the agent's name, e.g. a model: "Claude Opus 4.5".</param>
public sealed record AiAttribution(string Agent, string Vendor, AiSignal Signal, string Rule, string? Variant = null);

/// <summary>One path the history knows about, with the totals the shares are computed from.</summary>
public readonly record struct AiFileHistory(string Path, bool AtHead, FileKind Kind, int LinesAtHead, long Added, long AiAdded, int AiCommits, DateTimeOffset First);

/// <summary>Everything the summary needs. All of it is already in memory when the report is built.</summary>
public sealed record AiInputs(
    IReadOnlyList<CommitInfo> Commits,
    IReadOnlySet<string> Mainline,
    PatchFindings Patches,
    IEnumerable<AiFileHistory> Files,
    int People,
    DateTimeOffset Now);

public sealed partial class AiContributionService
{
    public const int RuleBookVersion = 1;

    // -----------------------------------------------------------------------------------------------------------------
    //  PART 1. THE RULE BOOK
    // -----------------------------------------------------------------------------------------------------------------

    private static AiRule Author(string id, string agent, string vendor, string pattern, string because, bool ownAccount = true) =>
        new("author." + id, AiSignal.Author, agent, vendor, pattern, because, OwnAccount: ownAccount);
    private static AiRule Trailer(string id, string agent, string vendor, string pattern, string because) =>
        new("trailer." + id, AiSignal.Trailer, agent, vendor, pattern, because);
    private static AiRule Message(string id, string agent, string vendor, string pattern, string because) =>
        new("message." + id, AiSignal.Message, agent, vendor, pattern, because);
    private static AiRule Tooling(string id, string agent, string vendor, string kind, string pattern, string because) =>
        new("tooling." + id, AiSignal.Tooling, agent, vendor, pattern, because, Kind: kind);

    public static readonly IReadOnlyList<AiRule> Rules =
    [
        // ---- Author: the commit's author or committer, read as "Name <e-mail>" ----
        Author("copilot-agent", "GitHub Copilot", "GitHub", @"^copilot-swe-agent(\[bot\])? <|\+Copilot@users\.noreply\.github\.com>$",
            "The Copilot coding agent commits under its own GitHub account."),
        Author("devin", "Devin", "Cognition", @"^devin-ai-integration(\[bot\])? <|\+devin-ai-integration\[bot\]@users\.noreply\.github\.com>$",
            "Devin commits under its GitHub App account."),
        Author("cursor-agent", "Cursor", "Anysphere", @"^Cursor Agent <|<cursoragent@cursor\.com>$",
            "Cursor's background agent commits as Cursor Agent, with Cursor's own address."),
        Author("claude", "Claude Code", "Anthropic", @"^claude\[bot\] <|\+claude\[bot\]@users\.noreply\.github\.com>$|<noreply@anthropic\.com>$",
            "The Claude GitHub App commits as claude[bot]; Anthropic's no-reply address belongs to no person."),
        Author("openhands", "OpenHands", "All Hands AI", @"^openhands(-agent)?(\[bot\])? <|<openhands@all-hands\.dev>$",
            "OpenHands commits under its own name and address."),
        Author("jules", "Jules", "Google", @"^google-labs-jules(\[bot\])? <|\+google-labs-jules\[bot\]@users\.noreply\.github\.com>$",
            "Jules commits under its GitHub App account."),
        Author("codex", "OpenAI Codex", "OpenAI", @"^chatgpt-codex-connector(\[bot\])? <|\+chatgpt-codex-connector\[bot\]@users\.noreply\.github\.com>$",
            "The Codex connector commits under its GitHub App account."),
        Author("amazon-q", "Amazon Q Developer", "Amazon", @"^amazon-q-developer(\[bot\])? <",
            "Amazon Q Developer commits under its GitHub App account."),
        Author("sweep", "Sweep", "Sweep AI", @"^sweep-ai(\[bot\])? <", "Sweep commits under its GitHub App account."),
        Author("codegen", "Codegen", "Codegen", @"^codegen-sh(\[bot\])? <", "Codegen commits under its GitHub App account."),
        Author("factory", "Factory Droid", "Factory", @"^factory-droid(\[bot\])? <", "Factory's Droid commits under its GitHub App account."),
        Author("lovable", "Lovable", "Lovable", @"^(lovable-dev|gpt-engineer-app)(\[bot\])? <", "Lovable commits under its GitHub App account."),
        Author("sourcery", "Sourcery", "Sourcery", @"^sourcery-ai(\[bot\])? <", "Sourcery commits its refactorings under its GitHub App account."),
        Author("aider", "Aider", "Aider", @"\(aider\) <",
            "Aider adds \"(aider)\" to the author's name on commits it wrote. The account is still the person's.", ownAccount: false),

        // ---- Trailer: the value of Co-authored-by, Assisted-by or Generated-by, read as "Name <e-mail>" ----
        Trailer("claude", "Claude Code", "Anthropic", @"<noreply@anthropic\.com>$",
            "Claude Code signs its commits with a Co-Authored-By trailer at Anthropic's no-reply address."),
        Trailer("copilot", "GitHub Copilot", "GitHub", @"^(GitHub )?Copilot <|\+Copilot@users\.noreply\.github\.com>$|^copilot-swe-agent(\[bot\])? <",
            "GitHub adds Copilot as a co-author to commits it helped write."),
        Trailer("cursor", "Cursor", "Anysphere", @"^Cursor Agent <|<cursoragent@cursor\.com>$",
            "Cursor adds itself as a co-author to commits its agent made."),
        Trailer("aider", "Aider", "Aider", @"^aider\b[^<]*<|@aider\.chat>$",
            "Aider adds itself as a co-author, usually naming the model it used."),
        Trailer("codex", "OpenAI Codex", "OpenAI", @"^(OpenAI )?Codex( CLI)? <|^ChatGPT <|@openai\.com>$|^chatgpt-codex-connector(\[bot\])? <",
            "Codex and ChatGPT are product names, and openai.com addresses are OpenAI's."),
        Trailer("gemini", "Gemini", "Google", @"^Gemini (CLI|Code Assist) <|^gemini-cli(\[bot\])? <",
            "Gemini CLI and Gemini Code Assist are product names."),
        Trailer("devin", "Devin", "Cognition", @"^devin-ai-integration(\[bot\])? <|\+devin-ai-integration\[bot\]@users\.noreply\.github\.com>$",
            "Devin's GitHub App account named as a co-author."),
        Trailer("amp", "Amp", "Sourcegraph", @"@ampcode\.com>$", "Amp adds itself as a co-author at its own address."),
        Trailer("openhands", "OpenHands", "All Hands AI", @"^openhands <|@all-hands\.dev>$", "OpenHands adds itself as a co-author."),
        Trailer("opencode", "opencode", "SST", @"^opencode <|@opencode\.ai>$", "opencode adds itself as a co-author."),
        Trailer("windsurf", "Windsurf", "Windsurf", @"^Windsurf <|@(windsurf|codeium)\.com>$", "Windsurf is a product name, and the addresses are its maker's."),
        Trailer("roo", "Roo Code", "Roo Code", @"^Roo Code <", "Roo Code is a product name."),
        Trailer("jules", "Jules", "Google", @"^google-labs-jules(\[bot\])? <", "Jules' GitHub App account named as a co-author."),
        Trailer("amazon-q", "Amazon Q Developer", "Amazon", @"^Amazon Q( Developer)? <|^amazon-q-developer(\[bot\])? <", "Amazon Q is a product name."),
        Trailer("factory", "Factory Droid", "Factory", @"^factory-droid(\[bot\])? <", "Factory's GitHub App account named as a co-author."),

        // ---- Message: a marker the agent writes into the commit message itself ----
        Message("claude-code", "Claude Code", "Anthropic", @"Generated with \[?Claude Code\b",
            "Claude Code ends its commit messages with \"Generated with Claude Code\"."),
        Message("aider", "Aider", "Aider", @"\Aaider: ", "Aider prefixes the subject of commits it wrote with \"aider: \"."),
        Message("amp-thread", "Amp", "Sourcegraph", @"^Amp-Thread(-ID)?:\s*https://ampcode\.com/", "Amp links the thread that produced the commit."),
        Message("replit", "Replit Agent", "Replit", @"^Replit-Commit-Author:\s*Agent\b", "Replit marks the commits its agent made."),
        Message("codex-task", "OpenAI Codex", "OpenAI", @"chatgpt\.com/codex/tasks/|Generated (with|by) \[?(OpenAI )?Codex\b",
            "A Codex task link, or Codex naming itself as the generator."),
        Message("devin-session", "Devin", "Cognition", @"app\.devin\.ai/sessions/", "A link to the Devin session that produced the change."),
        Message("jules-task", "Jules", "Google", @"jules\.google\.com/(task|session)s?/", "A link to the Jules task that produced the change."),
        Message("copilot", "GitHub Copilot", "GitHub", @"Generated (with|by) \[?(GitHub )?Copilot\b", "Copilot named as the generator."),
        Message("cursor", "Cursor", "Anysphere", @"Generated (with|by) \[?Cursor\b", "Cursor named as the generator."),
        Message("gemini", "Gemini", "Google", @"Generated (with|by) \[?Gemini\b", "Gemini named as the generator."),
        Message("opencode", "opencode", "SST", @"Generated (with|by) \[?opencode\b", "opencode named as the generator."),
        Message("windsurf", "Windsurf", "Windsurf", @"Generated (with|by) \[?(Windsurf|Cascade)\b", "Windsurf named as the generator."),

        // ---- Tooling: files that set a repository up for an agent. Reported; never counted as contribution. ----
        // Local files come first: a personal settings or history file is a different finding from shared set-up.
        Tooling("claude-local", "Claude Code", "Anthropic", "local", @"(^|/)\.claude/settings\.local\.json$",
            "One person's Claude Code settings. Meant to stay on their machine."),
        Tooling("aider-local", "Aider", "Aider", "local", @"(^|/)\.aider\.(chat\.history\.md|input\.history|llm\.history)$|(^|/)\.aider\.tags\.cache",
            "Aider's chat history and caches. Meant to stay on one machine."),
        Tooling("claude-instructions", "Claude Code", "Anthropic", "instructions", @"(^|/)CLAUDE\.md$|(^|/)\.claude/(rules|commands|agents|skills)/",
            "Instructions, commands and skills that Claude Code reads."),
        Tooling("claude-settings", "Claude Code", "Anthropic", "settings", @"(^|/)\.claude/|^\.mcp\.json$",
            "Claude Code project settings."),
        Tooling("claude-workflow", "Claude Code", "Anthropic", "workflow", @"^\.github/workflows/claude[^/]*\.ya?ml$",
            "A workflow that runs Claude in CI."),
        Tooling("agents-md", "Shared agent instructions", "AGENTS.md", "instructions", @"(^|/)AGENTS\.md$",
            "AGENTS.md is read by Codex, Cursor, Copilot, Amp and others."),
        Tooling("copilot-instructions", "GitHub Copilot", "GitHub", "instructions",
            @"^\.github/copilot-instructions\.md$|^\.github/instructions/.+\.instructions\.md$|^\.github/(prompts|chatmodes|agents)/",
            "Instructions and prompts that GitHub Copilot reads."),
        Tooling("copilot-workflow", "GitHub Copilot", "GitHub", "workflow", @"^\.github/workflows/copilot-setup-steps\.ya?ml$",
            "The environment set-up for the Copilot coding agent."),
        Tooling("cursor-instructions", "Cursor", "Anysphere", "instructions", @"(^|/)\.cursorrules$|(^|/)\.cursor/rules/", "Rules that Cursor reads."),
        Tooling("cursor-settings", "Cursor", "Anysphere", "settings", @"(^|/)\.cursor/|(^|/)\.cursorignore$|(^|/)\.cursorindexingignore$", "Cursor project settings."),
        Tooling("aider-settings", "Aider", "Aider", "settings", @"(^|/)\.aider\.conf\.ya?ml$|(^|/)\.aiderignore$|(^|/)\.aider\.model\.", "Aider project settings."),
        Tooling("windsurf", "Windsurf", "Windsurf", "instructions", @"(^|/)\.windsurfrules$|(^|/)\.windsurf/", "Rules that Windsurf reads."),
        Tooling("cline", "Cline", "Cline", "instructions", @"(^|/)\.clinerules(/|$)|(^|/)\.clineignore$", "Rules that Cline reads."),
        Tooling("roo", "Roo Code", "Roo Code", "instructions", @"(^|/)\.roo/|(^|/)\.roorules$|(^|/)\.roomodes$", "Rules and modes that Roo Code reads."),
        Tooling("gemini", "Gemini", "Google", "instructions", @"(^|/)GEMINI\.md$|(^|/)\.gemini/", "Instructions and settings that Gemini CLI reads."),
        Tooling("codex", "OpenAI Codex", "OpenAI", "settings", @"(^|/)\.codex/", "Codex project settings."),
        Tooling("continue", "Continue", "Continue", "settings", @"(^|/)\.continue/|(^|/)\.continuerules$", "Continue project settings."),
        Tooling("junie", "Junie", "JetBrains", "instructions", @"(^|/)\.junie/", "Guidelines that JetBrains Junie reads."),
        Tooling("kiro", "Kiro", "Amazon", "instructions", @"(^|/)\.kiro/", "Specs and steering files that Kiro reads."),
        Tooling("amazon-q", "Amazon Q Developer", "Amazon", "instructions", @"(^|/)\.amazonq/", "Rules that Amazon Q Developer reads."),
        Tooling("opencode", "opencode", "SST", "settings", @"^opencode\.jsonc?$|(^|/)\.opencode/", "opencode project settings."),
        Tooling("openhands", "OpenHands", "All Hands AI", "instructions", @"(^|/)\.openhands/", "Instructions that OpenHands reads."),
        Tooling("goose", "Goose", "Block", "instructions", @"(^|/)\.goosehints$", "Hints that Goose reads."),
        Tooling("replit", "Replit Agent", "Replit", "instructions", @"^replit\.md$", "The notes Replit Agent keeps about the project."),
    ];

    /// <summary>Trailer keys whose value may name an agent.</summary>
    private static readonly string[] TrailerKeys = ["Co-authored-by", "Assisted-by", "Generated-by", "AI-assisted-by"];

    /// <summary>
    /// A person's own disclosure of AI help that names a tool the rule book does not know. Unlike the other trailer
    /// rules, this one reads the whole line, "Key: value", and it counts:
    ///   - AI-assisted-by, whatever it names: the key itself says what it is;
    ///   - Assisted-by or Generated-by, only when the value is written as tool:model (the form the Linux kernel asks
    ///     for, "Assisted-by: SomeAgent:model-1") or itself says AI, LLM, GPT, chatbot or language model.
    /// Assisted-by and Generated-by are also used to thank a person and to name a script. So a value with an e-mail
    /// address, or one that says nothing about AI ("Generated-by: scripts/update.sh"), does not count.
    /// </summary>
    public static readonly AiRule DisclosedRule = new("trailer.disclosed", AiSignal.Trailer, "AI tool (not in the rule book)", "",
        @"^AI-assisted-by: .|^(Assisted-by|Generated-by): ([a-z][\w.-]*:[\w.-]+[^<@]*|[^<@]*((?-i:\bAI\b)|\bLLM\b|GPT|chatbot|language model)[^<@]*)$",
        "The person who made the commit wrote down that an AI tool helped, in a trailer that says so.");

    // -----------------------------------------------------------------------------------------------------------------
    //  PART 2. THE NUMBERS THAT TURN SHARES INTO WORDS
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Share of today's code below which AI use is called "light".</summary>
    public const double LightBelowPct = 10;
    /// <summary>Below this, "moderate".</summary>
    public const double ModerateBelowPct = 35;
    /// <summary>Below this, "heavy"; at or above it, "dominant".</summary>
    public const double HeavyBelowPct = 65;
    /// <summary>Both groups need this many commits before the report says one is better or worse than the other.</summary>
    public const int MinCommitsToCompare = 20;
    /// <summary>A commit over this many changed lines, or files, is "giant" (the same line the rest of the report draws).</summary>
    public const int GiantLines = 2000;
    public const int GiantFiles = 100;

    public static readonly IReadOnlyList<string> Method =
    [
        "Every commit is checked against the rule book in a fixed order: who authored or committed it, then the trailers at the end of its message, then markers in the message. The first rule that matches decides, and the commit is counted once.",
        "A commit that declares an agent counts whole. Git does not record which of its lines the agent wrote and which the person wrote, so the commit is not split.",
        "Share of commits = commits that declare an agent ÷ commits considered. Merges are left out, and so are commits by automation that is not an AI agent, such as dependency and CI bots.",
        "Share of lines = lines those commits added ÷ lines all considered commits added. Generated files, lockfiles, vendored code and binaries are left out. Deleted lines do not count.",
        "Share of today's code is an estimate. For each source and test file at HEAD: the fraction of all lines ever added to that file that AI-declared commits added, weighted by the file's size today, renames followed. It is not a line-by-line blame.",
        $"The level is read from the share of today's code: light under {LightBelowPct:0}%, moderate under {ModerateBelowPct:0}%, heavy under {HeavyBelowPct:0}%, dominant from there up. With no source files it is read from the share of lines.",
        "Agent files in the tree (CLAUDE.md, AGENTS.md, .cursor/ and the like) show that the repository is set up for an agent. They are reported, and never make a commit count.",
        $"The comparison with other commits is given as plain figures. It is marked better or worse only when both groups have at least {MinCommitsToCompare} commits.",
        "AI use does not move the ARK score in either direction. What the code is like is scored the same way whoever wrote it.",
    ];

    public static readonly IReadOnlyList<string> Limits =
    [
        "Every figure is a floor. Completions accepted in an editor, answers pasted from a chat, and agents whose trailers were switched off leave nothing in git, so the true share can only be higher.",
        "A trailer is a statement by whoever made the commit. It can be removed from a commit an agent wrote, or added to one it did not.",
        "A squash merge keeps only what is in the squashed message. Trailers on the commits that were squashed away are gone.",
        "Nothing is inferred from coding style, commit size, wording or timing.",
        "The rule book knows the agents it lists. An agent missing from it is not seen until a rule is added.",
    ];

    // -----------------------------------------------------------------------------------------------------------------
    //  PART 1, APPLIED. One commit in, one verdict out.
    // -----------------------------------------------------------------------------------------------------------------

    private static readonly AiRule[] AuthorRules = Rules.Where(r => r.Signal == AiSignal.Author).ToArray();
    private static readonly AiRule[] TrailerRules = Rules.Where(r => r.Signal == AiSignal.Trailer).ToArray();
    private static readonly AiRule[] MessageRules = Rules.Where(r => r.Signal == AiSignal.Message).ToArray();
    private static readonly AiRule[] ToolingRules = Rules.Where(r => r.Signal == AiSignal.Tooling).ToArray();
    private static readonly Dictionary<string, AiRule> ById = Rules.Append(DisclosedRule).ToDictionary(r => r.Id, StringComparer.Ordinal);

    // One pass decides whether any rule of a kind could match; only then are the rules tried one by one.
    private static readonly Regex AnyMessage = Any(MessageRules, RegexOptions.Multiline);
    private static readonly Regex AnyTooling = Any(ToolingRules, RegexOptions.None);

    private static Regex Any(IEnumerable<AiRule> rules, RegexOptions extra) =>
        new(string.Join("|", rules.Select(r => "(?:" + r.Pattern + ")")), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | extra);

    [GeneratedRegex(@"^[ \t]*(Co-authored-by|Assisted-by|Generated-by|AI-assisted-by)[ \t]*:[ \t]*(.+?)[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TrailerLine();

    /// <summary>A message is read up to this length from each end. Trailers and markers sit at the top or the bottom.</summary>
    private const int MaxMessageRead = 16 * 1024;

    private readonly Dictionary<(string, string), AiRule?> _identities = [];

    public static AiRule? Rule(string id) => ById.GetValueOrDefault(id);

    /// <summary>Is this name and address an agent's? The same few identities recur in thousands of commits, so the answer is remembered.</summary>
    private AiRule? Identity(string name, string email)
    {
        if (_identities.TryGetValue((name, email), out var known)) return known;
        var who = $"{name} <{email}>";
        var rule = AuthorRules.FirstOrDefault(r => r.Regex.IsMatch(who));
        _identities[(name, email)] = rule;
        return rule;
    }

    /// <summary>True when the identity is an agent's own account, which must not be counted as a person.</summary>
    public bool IsAgentAccount(string name, string email) => Identity(name, email) is { OwnAccount: true };

    /// <summary>
    /// The verdict on one commit. Checks, in order: author, committer, trailers, message. The first match wins.
    /// Returns null when nothing in the commit declares an agent.
    /// </summary>
    public AiAttribution? Attribute(string authorName, string authorEmail, string committerName, string committerEmail, string subject, string body)
    {
        // 1. Author, then committer.
        if ((Identity(authorName, authorEmail) ?? Identity(committerName, committerEmail)) is { } byWho)
            return new AiAttribution(byWho.Agent, byWho.Vendor, AiSignal.Author, byWho.Id);

        if (body.Length > 2 * MaxMessageRead) body = string.Concat(body.AsSpan(0, MaxMessageRead), "\n", body.AsSpan(body.Length - MaxMessageRead));

        // 2. Trailers. A trailer naming a known agent wins over a disclosure that names nothing known.
        if (body.Contains("-by", StringComparison.OrdinalIgnoreCase))
        {
            AiAttribution? disclosed = null;
            foreach (Match m in TrailerLine().Matches(body))
            {
                var value = m.Groups[2].Value;
                if (value.Length > 200) value = value[..200];
                if (TrailerRules.FirstOrDefault(r => r.Regex.IsMatch(value)) is { } named)
                    return new AiAttribution(named.Agent, named.Vendor, AiSignal.Trailer, named.Id, Variant(value, named.Agent));
                if (disclosed is null && DisclosedRule.Regex.IsMatch(m.Groups[1].Value + ": " + value))
                    disclosed = new AiAttribution(DisclosedRule.Agent, DisclosedRule.Vendor, AiSignal.Trailer, DisclosedRule.Id, Variant(value, ""));
            }
            if (disclosed is not null) return disclosed;
        }

        // 3. Markers in the message.
        var message = subject + "\n" + body;
        if (AnyMessage.IsMatch(message) && MessageRules.FirstOrDefault(r => r.Regex.IsMatch(message)) is { } marked)
            return new AiAttribution(marked.Agent, marked.Vendor, AiSignal.Message, marked.Id);

        return null;
    }

    /// <summary>
    /// The name a trailer used, kept when it says more than the agent's name (usually the model: "Claude Opus 4.5").
    /// "Claude" for Claude Code, "Copilot" for GitHub Copilot and "Cursor Agent" for Cursor say nothing more.
    /// </summary>
    private static string? Variant(string trailerValue, string agent)
    {
        var lt = trailerValue.IndexOf('<');
        var name = (lt < 0 ? trailerValue : trailerValue[..lt]).Trim();
        var bare = name.EndsWith(" agent", StringComparison.OrdinalIgnoreCase) ? name[..^6].TrimEnd() : name;
        if (bare.Length == 0 || agent.Contains(bare, StringComparison.OrdinalIgnoreCase)) return null;
        return name.Length > 40 ? name[..40] : name;
    }

    /// <summary>The tooling rule a path matches, or null. A path is set-up, never contribution.</summary>
    public static AiRule? ToolingFor(string path) =>
        AnyTooling.IsMatch(path) ? ToolingRules.FirstOrDefault(r => r.Regex.IsMatch(path)) : null;

    public static string EvidenceText(AiSignal signal) => signal switch
    {
        AiSignal.Author => "the author or committer is the agent",
        AiSignal.Trailer => "a trailer in the message names the agent",
        AiSignal.Message => "the message carries the agent's marker",
        _ => "an agent's file is in the tree",
    };

    // -----------------------------------------------------------------------------------------------------------------
    //  PART 3. THE SUMMARY: shares, agents, the comparison, and the words that describe them
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Lines a commit added that a person or an agent plausibly wrote.</summary>
    private static (long Added, long Changed, int Files) Written(CommitInfo c)
    {
        long added = 0, changed = 0;
        var files = 0;
        foreach (var f in c.Files)
        {
            if (f.Binary || PathClassifier.IsGenerated(f.Path)) continue;
            added += f.Added;
            changed += f.Added + f.Deleted;
            files++;
        }
        return (added, changed, files);
    }

    private sealed class Group
    {
        public int Commits, Giant, Code, CodeWithTests, Reverted, Fixes, Signed, Debt, Suppressions, Secrets;
        public long Added, MessageScore;
        public readonly List<double> Sizes = [];
    }

    public AiSection Summarise(AiInputs x)
    {
        var s = new AiSection { RuleBookVersion = RuleBookVersion, Method = [.. Method], Limits = [.. Limits], PeopleConsidered = x.People };

        // Which commits are considered: no merges, and no automation that is not an AI agent.
        var considered = x.Commits.Where(c => !c.IsMerge && (c.Ai is not null || !c.Who.IsBot)).ToList();
        var reverted = RevertedShas(x.Commits);
        var secretsBySha = x.Patches.Secrets.Where(f => !PathClassifier.IsFixturePath(f.File)).GroupBy(f => f.Sha).ToDictionary(g => g.Key, g => g.Count());

        var ai = new Group();
        var others = new Group();
        var byQuarter = new SortedDictionary<string, (int Commits, int Ai, long Added, long AiAdded)>(StringComparer.Ordinal);
        var agents = new Dictionary<string, AgentTally>(StringComparer.Ordinal);
        var rules = new Dictionary<string, int>(StringComparer.Ordinal);
        var users = new HashSet<Identity>();
        var examples = new List<(CommitInfo Commit, long Changed)>();
        int recent90 = 0, recent90Ai = 0, recent365 = 0, recent365Ai = 0;

        foreach (var c in considered)
        {
            var (added, changed, files) = Written(c);
            var g = c.Ai is null ? others : ai;
            g.Commits++;
            g.Added += added;
            g.Sizes.Add(changed);
            if (changed > GiantLines || files > GiantFiles) g.Giant++;
            if (c.Files.Any(f => PathClassifier.Kind(f.Path) == FileKind.Code))
            {
                g.Code++;
                if (c.Files.Any(f => PathClassifier.IsTest(f.Path))) g.CodeWithTests++;
            }
            if (reverted.Contains(c.Sha)) g.Reverted++;
            if (c.Type == "fix") g.Fixes++;
            if (c.Signature != 'N') g.Signed++;
            g.MessageScore += Math.Max(0, c.MessageScore);
            if (x.Patches.PerCommit.TryGetValue(c.Sha, out var signals))
            {
                g.Debt += signals.DebtAdded;
                g.Suppressions += signals.SuppressionsAdded;
            }
            g.Secrets += secretsBySha.GetValueOrDefault(c.Sha);

            var quarter = ReportBuilder.Quarter(c.AuthorDate);
            var q = byQuarter.GetValueOrDefault(quarter);
            byQuarter[quarter] = (q.Commits + 1, q.Ai + (c.Ai is null ? 0 : 1), q.Added + added, q.AiAdded + (c.Ai is null ? 0 : added));

            var age = (x.Now - c.AuthorDate).TotalDays;
            if (age is >= 0 and <= 365) { recent365++; if (c.Ai is not null) recent365Ai++; }
            if (age is >= 0 and <= 90) { recent90++; if (c.Ai is not null) recent90Ai++; }

            if (c.Ai is not { } verdict) continue;
            switch (verdict.Signal)
            {
                case AiSignal.Author: s.AgentAuthored++; break;
                case AiSignal.Trailer: s.CoAuthored++; break;
                default: s.MessageMarked++; break;
            }
            if (verdict.Signal == AiSignal.Author && x.Mainline.Contains(c.Sha) && !c.HasPrRef) s.AgentDirectCommits++;
            if (!c.Who.IsBot) users.Add(c.Who);
            rules[verdict.Rule] = rules.GetValueOrDefault(verdict.Rule) + 1;
            if (!agents.TryGetValue(verdict.Agent, out var tally)) agents[verdict.Agent] = tally = new AgentTally(verdict.Agent, verdict.Vendor, c.AuthorDate);
            tally.Add(c, verdict, added);
            examples.Add((c, changed));
        }

        // ---- the three shares ----
        s.Commits = ai.Commits;
        s.CommitsConsidered = considered.Count;
        s.CommitPct = ReportBuilder.Pct(ai.Commits, considered.Count);
        s.LinesAdded = ai.Added;
        s.LinesConsidered = ai.Added + others.Added;
        s.LinePct = ReportBuilder.Pct(ai.Added, s.LinesConsidered);

        double headLines = 0, headAi = 0;
        var files2 = new List<(AiFileHistory File, double AiLines, double Share)>();
        var tooling = new List<AiToolingPoint>();
        foreach (var f in x.Files)
        {
            if (ToolingFor(f.Path) is { } rule) tooling.Add(new AiToolingPoint(rule.Agent, f.Path, rule.Kind, f.AtHead, f.First, rule.Id));
            if (!f.AtHead || f.LinesAtHead <= 0 || f.Kind is not (FileKind.Code or FileKind.Test)) continue;
            headLines += f.LinesAtHead;
            if (f.AiAdded <= 0 || f.Added <= 0) continue;
            var share = Math.Min(1.0, f.AiAdded / (double)f.Added);
            headAi += f.LinesAtHead * share;
            files2.Add((f, f.LinesAtHead * share, share));
        }
        s.HeadLinesConsidered = (long)headLines;
        s.HeadLines = (long)Math.Round(headAi);
        s.HeadPct = ReportBuilder.Pct(headAi, headLines);

        s.Last90CommitPct = ReportBuilder.Pct(recent90Ai, recent90);
        s.Last365CommitPct = ReportBuilder.Pct(recent365Ai, recent365);
        s.PeopleUsing = users.Count;
        s.SecretsIntroduced = ai.Secrets;
        if (examples.Count > 0)
        {
            s.FirstSeen = examples.Min(e => e.Commit.AuthorDate);
            s.LastSeen = examples.Max(e => e.Commit.AuthorDate);
        }

        // ---- agents, set-up, evidence ----
        s.Agents = agents.Values.OrderByDescending(a => a.Commits).ThenBy(a => a.Agent, StringComparer.Ordinal).Take(20)
            .Select(a => new AiAgentPoint(a.Agent, a.Vendor, a.Commits, ReportBuilder.Pct(a.Commits, considered.Count), a.Added, a.Authored, a.CoAuthored, a.Marked,
                a.People.Count, a.First, a.Last,
                a.Variants.OrderByDescending(v => v.Value).ThenBy(v => v.Key, StringComparer.Ordinal).Take(4).Select(v => $"{v.Key} × {v.Value:N0}").ToList()))
            .ToList();
        s.Tooling = tooling.OrderByDescending(t => t.AtHead).ThenBy(t => t.Since).ThenBy(t => t.Path, StringComparer.Ordinal).Take(40).ToList();
        s.HasInstructions = tooling.Any(t => t.AtHead && t.Kind == "instructions");
        s.RulesFired = rules.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (Rule: ById[kv.Key], Count: kv.Value))
            .Select(h => new AiRuleHit(h.Rule.Id, h.Rule.Agent, h.Rule.Signal.ToString(), h.Rule.Because, h.Count)).ToList();
        s.Examples = examples.OrderByDescending(e => e.Commit.AuthorDate).Take(12)
            .Select(e => new AiCommitPoint(e.Commit.Short, ReportBuilder.Clip(e.Commit.Subject, 110), e.Commit.Who.Name, e.Commit.AuthorDate,
                e.Commit.Ai!.Agent + (e.Commit.Ai.Variant is { } v ? $" ({v})" : ""), EvidenceText(e.Commit.Ai.Signal), e.Commit.Ai.Rule, e.Changed)).ToList();
        s.Files = files2.Where(f => f.File.LinesAtHead >= 20).OrderByDescending(f => f.AiLines).ThenBy(f => f.File.Path, StringComparer.Ordinal).Take(12)
            .Select(f => new AiFilePoint(f.File.Path, f.File.LinesAtHead, Math.Round(100 * f.Share, 1), f.File.AiCommits)).ToList();

        // ---- over time: quarters with enough commits to mean something ----
        foreach (var (quarter, q) in byQuarter.TakeLast(24))
        {
            if (q.Commits < 5) continue;
            s.CommitsQuarterly.Add(new QuarterValue(quarter, ReportBuilder.Pct(q.Ai, q.Commits), q.Commits));
            if (q.Added > 0) s.LinesQuarterly.Add(new QuarterValue(quarter, ReportBuilder.Pct(q.AiAdded, q.Added), (int)Math.Min(int.MaxValue, q.Added)));
        }

        Compare(s, ai, others);
        Describe(s);
        return s;
    }

    private sealed class AgentTally(string agent, string vendor, DateTimeOffset first)
    {
        public readonly string Agent = agent, Vendor = vendor;
        public int Commits, Authored, CoAuthored, Marked;
        public long Added;
        public DateTimeOffset First = first, Last = first;
        public readonly HashSet<Identity> People = [];
        public readonly Dictionary<string, int> Variants = new(StringComparer.Ordinal);

        public void Add(CommitInfo c, AiAttribution verdict, long added)
        {
            Commits++;
            Added += added;
            if (verdict.Signal == AiSignal.Author) Authored++;
            else if (verdict.Signal == AiSignal.Trailer) CoAuthored++;
            else Marked++;
            if (c.AuthorDate < First) First = c.AuthorDate;
            if (c.AuthorDate > Last) Last = c.AuthorDate;
            if (!c.Who.IsBot) People.Add(c.Who);
            if (verdict.Variant is { } v) Variants[v] = Variants.GetValueOrDefault(v) + 1;
        }
    }

    /// <summary>Commits that a later commit says it reverts ("This reverts commit …"), by full hash.</summary>
    private static HashSet<string> RevertedShas(IReadOnlyList<CommitInfo> commits)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        string[]? sorted = null;
        foreach (var c in commits)
        {
            if (c.RevertsSha is not { } sha) continue;
            if (sha.Length == 40) { result.Add(sha); continue; }
            sorted ??= commits.Select(o => o.Sha).Order(StringComparer.Ordinal).ToArray();
            var i = Array.BinarySearch(sorted, sha, StringComparer.Ordinal);
            if (i < 0) i = ~i;
            if (i < sorted.Length && sorted[i].StartsWith(sha, StringComparison.Ordinal)) result.Add(sorted[i]);
        }
        return result;
    }

    /// <summary>
    /// The same checks the rest of the report makes, run separately over AI-declared commits and over people's other
    /// commits. A row is marked good or warn only when the sample is large enough and the gap is not noise:
    /// at least <paramref name="floor"/> apart, and at least a fifth of the larger value.
    /// </summary>
    private static void Compare(AiSection s, Group ai, Group others)
    {
        s.ComparisonReliable = ai.Commits >= MinCommitsToCompare && others.Commits >= MinCommitsToCompare;
        s.ComparisonNote = ai.Commits == 0 ? ""
            : s.ComparisonReliable ? $"{ai.Commits:N0} AI-declared commits against {others.Commits:N0} others."
            : $"{ai.Commits:N0} AI-declared commits against {others.Commits:N0} others: too few on one side to call either better. The figures are shown as they are.";
        if (ai.Commits == 0) return;

        void Row(string key, string check, double a, double o, string unit, bool? lowerIsBetter, double floor, string meaning)
        {
            var tone = "neutral";
            var gap = Math.Abs(a - o);
            if (s.ComparisonReliable && lowerIsBetter is { } lower && gap >= floor && gap >= 0.2 * Math.Max(Math.Abs(a), Math.Abs(o)))
                tone = (a < o) == lower ? "good" : "warn";
            s.Comparison.Add(new AiComparison(key, check, Math.Round(a, 1), Math.Round(o, 1), unit, tone, meaning));
        }
        static double PerThousand(long n, long lines) => lines <= 0 ? 0 : 1000.0 * n / lines;

        Row("size", "Median lines changed per commit", ReportBuilder.Median(ai.Sizes), ReportBuilder.Median(others.Sizes), "lines", true, 50,
            "Smaller commits are easier to review and to undo.");
        Row("giant", $"Commits over {GiantLines:N0} lines or {GiantFiles} files", ReportBuilder.Pct(ai.Giant, ai.Commits), ReportBuilder.Pct(others.Giant, others.Commits), "%", true, 3,
            "A change this large cannot really be reviewed.");
        Row("tests", "Code commits that also change a test", ReportBuilder.Pct(ai.CodeWithTests, ai.Code), ReportBuilder.Pct(others.CodeWithTests, others.Code), "%", false, 8,
            "Whether tests travel with the code.");
        Row("reverted", "Commits later reverted", ReportBuilder.Pct(ai.Reverted, ai.Commits), ReportBuilder.Pct(others.Reverted, others.Commits), "%", true, 1,
            "How often a change had to be backed out.");
        Row("fixes", "Commits that are fixes", ReportBuilder.Pct(ai.Fixes, ai.Commits), ReportBuilder.Pct(others.Fixes, others.Commits), "%", null, 0,
            "What the work is for. Neither direction is better.");
        Row("debt", "TODO, FIXME and HACK added per 1,000 lines", PerThousand(ai.Debt, ai.Added), PerThousand(others.Debt, others.Added), "per1000", true, 0.5,
            "Work left for later.");
        Row("suppressions", "Warnings silenced per 1,000 lines", PerThousand(ai.Suppressions, ai.Added), PerThousand(others.Suppressions, others.Added), "per1000", true, 0.3,
            "Warnings switched off instead of fixed.");
        Row("messages", "Commit message score", ai.Commits == 0 ? 0 : ai.MessageScore / (double)ai.Commits, others.Commits == 0 ? 0 : others.MessageScore / (double)others.Commits, "score", false, 8,
            "Out of 100, by the same scoring as the rest of the report.");
        Row("signed", "Signed commits", ReportBuilder.Pct(ai.Signed, ai.Commits), ReportBuilder.Pct(others.Signed, others.Commits), "%", null, 0,
            "Agents that commit under their own account usually sign; trailers say nothing about signing.");

        // A credential is never a matter of sample size.
        s.Comparison.Add(new AiComparison("secrets", "Credentials introduced, outside tests and docs", ai.Secrets, others.Secrets, "count",
            ai.Secrets > 0 ? "warn" : "neutral", "Counted by the commit that first added each one."));
    }

    /// <summary>The level and the sentences. Every threshold used here is a constant in part 2.</summary>
    private static void Describe(AiSection s)
    {
        s.Basis = "Declared evidence only: the commit's author, a trailer such as Co-authored-by, or the agent's own marker in the message. Nothing is inferred from style.";
        var setUpFor = s.Tooling.Where(t => t.AtHead).Select(t => t.Agent).Distinct().ToList();

        if (s.Commits == 0)
        {
            s.Level = s.Tooling.Count > 0 ? "configured" : "none";
            s.Headline = s.Tooling.Count == 0
                ? "No commit in this history declares an AI agent, and no agent files were found. That is not proof that none was used: help that leaves no trace cannot be seen."
                : setUpFor.Count > 0
                    ? $"The repository is set up for {Join(setUpFor)}, but no commit declares an agent, so the share of AI-written code cannot be measured."
                    : "Agent files were committed in the past and are gone from HEAD. No commit declares an agent, so the share of AI-written code cannot be measured.";
            return;
        }

        var share = s.HeadLinesConsidered > 0 ? s.HeadPct : s.LinePct;
        s.Level = share < LightBelowPct ? "light" : share < ModerateBelowPct ? "moderate" : share < HeavyBelowPct ? "heavy" : "dominant";
        var top = s.Agents[0];
        var agents = s.Agents.Count == 1 ? $"All of it declares {top.Agent}." : $"{top.Agent} is the most used of {s.Agents.Count} agents.";
        var today = s.HeadLinesConsidered > 0 ? $" An estimated {s.HeadPct:0.#}% of the source code at HEAD came from those commits." : "";
        s.Headline = $"At least {s.CommitPct:0.#}% of commits ({s.Commits:N0} of {s.CommitsConsidered:N0}) and {s.LinePct:0.#}% of the lines ever added declare an AI agent.{today} {agents}";
    }

    private static string Join(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };
}
