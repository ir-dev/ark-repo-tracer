using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>How to hand the fix plan to one agent: what to do, and what to type where that helps.</summary>
/// <param name="Where">Where <paramref name="Command"/> is typed: "In a terminal" or "In the chat".</param>
public sealed record AgentTip(string Agent, string How, string? Where = null, string? Command = null);

/// <summary>
/// The agent to prefer for this repository, why, and the tips for the others.
/// </summary>
/// <param name="Best">Null when the repository gives no reason to prefer one agent.</param>
/// <param name="Because">One sentence, in words of our own.</param>
/// <param name="BestPath">The agent's instructions or settings file at HEAD. Read from the repository, so it is data.</param>
/// <param name="SharedInstructions">AGENTS.md is at HEAD.</param>
public sealed record AgentHandoffAdvice(AgentTip? Best, string Because, string? BestPath, bool SharedInstructions, IReadOnlyList<AgentTip> Others);

/// <summary>
/// Advice for the person, not for the agent: which agent to give the fix plan to, and how. It is shown beside the
/// plan and never written into it.
///
/// The preference comes from the trace alone. An agent that has both committed here and has its instructions at HEAD
/// comes first, then the one with the most declared commits, then one that is only set up. Agent names are the ones
/// <see cref="AiContributionService"/> gives them.
/// </summary>
public static class AgentHandoff
{
    /// <summary>AGENTS.md is recorded under this name: it belongs to no one agent.</summary>
    private const string Shared = "Shared agent instructions";

    private const string Ask = "work through it, one task at a time.";

    // {0} is the name of the downloaded plan. It is made of letters, digits, '-', '_' and '.', so it is safe to quote.
    private static readonly AgentTip[] Guide =
    [
        new("Claude Code",
            "Save the plan in the clone and start Claude Code there. Ask for a plan first (Shift+Tab switches to plan mode), then let it work task by task. It can open each pull request itself with the gh command.",
            "In a terminal", "claude \"Read {0} and " + Ask + "\""),
        new("GitHub Copilot",
            "The Copilot coding agent takes one issue and answers with one pull request, which is the shape this plan asks for. Paste a single task's prompt into an issue and assign the issue to Copilot. In the editor, switch the chat to agent mode and attach the saved plan."),
        new("Cursor",
            "Open the clone, switch the chat to Agent and bring the saved plan in with @. On a long plan give it one area at a time, so that each stays inside one conversation.",
            "In the chat", "@{0} Read this and " + Ask),
        new("OpenAI Codex",
            "Save the plan in the clone and start Codex there. Codex in the cloud takes one task and opens the pull request itself, so give it the single-task prompts.",
            "In a terminal", "codex \"Read {0} and " + Ask + "\""),
        new("Gemini",
            "Save the plan in the clone, start Gemini CLI there and bring the plan in with @.",
            "In the chat", "@{0} Read this and " + Ask),
        new("Cline",
            "Save the plan at the root of the clone, open it in VS Code and start a Cline task in Plan mode, where it reads and plans but cannot change a file or run a command. Bring the plan in with @/, agree what it will do, then switch to Act.",
            "In the chat", "@/{0} Read this and " + Ask),
        new("Crush",
            "Save the plan in the clone, run crush there and ask it to read the file. It asks before it runs a command: answer each time instead of starting it with --yolo, because this plan has it run git.",
            "Ask it", "Read {0} and " + Ask),
        new("Aider",
            "Aider commits as it goes, on the branch you are on, and does not open pull requests. Create the branch yourself, give it one task's prompt at a time, and open the pull request when it is done.",
            "In a terminal", "git switch -c ark/<task key> && aider --message-file <the task's file>"),
    ];

    private static readonly string[] CloudAgents = ["Devin", "Jules"];
    private const string CloudHow = "It works from a task and answers with a pull request. Start one session for each task with that task's prompt, not the whole plan.";

    public static AgentHandoffAdvice For(TraceReport r, string planFile)
    {
        var setUp = r.Ai.Tooling.Where(t => t.AtHead && t.Kind != "local").ToList();
        var files = setUp.Where(t => t.Agent != Shared)
            .GroupBy(t => t.Agent)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.Kind == "instructions" ? 0 : 1).ThenBy(t => t.Path.Length).First().Path);
        var commits = r.Ai.Agents.GroupBy(a => a.Agent).ToDictionary(g => g.Key, g => g.Sum(a => a.Commits));

        var best = commits.Keys.Union(files.Keys)
            .OrderByDescending(a => commits.ContainsKey(a) && files.ContainsKey(a))
            .ThenByDescending(a => commits.GetValueOrDefault(a))
            .ThenBy(a => a, StringComparer.Ordinal)
            .FirstOrDefault();

        var because = "";
        if (best is not null)
        {
            var n = commits.GetValueOrDefault(best);
            var made = $"It has made {Fmt.Count(n, "commit")} here";
            because = (n > 0, files.ContainsKey(best)) switch
            {
                (true, true) => made + " and the repository is set up for it:",
                (true, false) => made + (commits.Count > 1 ? ", more than any other agent." : ", so the people who work here already use it."),
                _ => "No commit declares it yet, but the repository is set up for it:",
            };
        }

        return new AgentHandoffAdvice(
            best is null ? null : Tip(best, planFile),
            because,
            best is null ? null : files.GetValueOrDefault(best),
            setUp.Any(t => t.Agent == Shared),
            Guide.Where(t => t.Agent != best).Select(t => Fill(t, planFile))
                .Append(new AgentTip(string.Join(", ", CloudAgents) + " and other agents that run in the cloud", CloudHow))
                .Append(Any("Any other agent", "the agent", planFile))
                .ToList());
    }

    private static AgentTip Tip(string agent, string planFile) =>
        Guide.FirstOrDefault(t => t.Agent == agent) is { } tip ? Fill(tip, planFile)
        : CloudAgents.Contains(agent) ? new AgentTip(agent, CloudHow)
        : Any(agent, agent, planFile);

    private static AgentTip Any(string label, string name, string planFile) =>
        new(label, $"Save the plan in the clone, start {name} there and ask it to read the file. On a long plan give it one area at a time.",
            "Ask it", $"Read {planFile} and {Ask}");

    private static AgentTip Fill(AgentTip tip, string planFile) =>
        tip.Command is null ? tip : tip with { Command = tip.Command.Replace("{0}", planFile) };
}
