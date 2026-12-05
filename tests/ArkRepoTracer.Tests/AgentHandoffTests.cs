using ArkRepoTracer.Models;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Tests;

/// <summary>Which agent the fix plan is best handed to, read from what the trace found.</summary>
public class AgentHandoffTests
{
    private const string Plan = "ark-fix-plan-shop-20260101.md";
    private static readonly DateTimeOffset Day = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static AiAgentPoint Agent(string name, int commits) => new(name, "", commits, 0, 0, 0, commits, 0, 1, Day, Day, []);
    private static AiToolingPoint File(string agent, string path, string kind = "instructions", bool atHead = true) => new(agent, path, kind, atHead, Day, "rule");

    private static AgentHandoffAdvice For(IEnumerable<AiAgentPoint>? agents = null, IEnumerable<AiToolingPoint>? tooling = null) =>
        AgentHandoff.For(new TraceReport { Ai = new AiSection { Agents = [.. agents ?? []], Tooling = [.. tooling ?? []] } }, Plan);

    [Fact]
    public void An_agent_that_both_commits_here_and_is_set_up_here_comes_first()
    {
        var advice = For(
            [Agent("GitHub Copilot", 40), Agent("Claude Code", 3)],
            [File("Claude Code", ".claude/settings.json", "settings"), File("Claude Code", "CLAUDE.md")]);

        Assert.Equal("Claude Code", advice.Best?.Agent);
        Assert.Equal("CLAUDE.md", advice.BestPath);                         // instructions before settings
        Assert.Contains("3 commits", advice.Because);
        Assert.Contains(Plan, advice.Best!.Command);
        Assert.DoesNotContain(advice.Others, t => t.Agent == "Claude Code");
        Assert.Contains(advice.Others, t => t.Agent == "GitHub Copilot");
    }

    [Fact]
    public void Without_a_set_up_agent_the_one_with_the_most_commits_is_preferred()
    {
        var advice = For([Agent("Cursor", 5), Agent("Aider", 12)]);

        Assert.Equal("Aider", advice.Best?.Agent);
        Assert.Null(advice.BestPath);
        Assert.Contains("more than any other agent", advice.Because);
        Assert.Contains("does not open pull requests", advice.Best!.How);   // the advice is the agent's own
    }

    [Fact]
    public void Files_that_are_gone_or_one_persons_own_do_not_count_and_AGENTS_md_names_no_agent()
    {
        var advice = For(tooling:
        [
            File("Cursor", ".cursorrules", atHead: false),
            File("Claude Code", ".claude/settings.local.json", "local"),
            File("Shared agent instructions", "AGENTS.md"),
        ]);

        Assert.Null(advice.Best);
        Assert.True(advice.SharedInstructions);
        Assert.Equal(10, advice.Others.Count);                              // eight by name, the cloud agents, any other
        Assert.Contains(advice.Others, t => t.Agent == "Cline" && t.Command!.StartsWith("@/" + Plan));
        Assert.Contains(advice.Others, t => t.Agent == "Crush");
    }

    [Fact]
    public void An_agent_with_no_advice_of_its_own_gets_the_general_advice_under_its_name()
    {
        var advice = For(tooling: [File("Windsurf", ".windsurfrules")]);

        Assert.Equal("Windsurf", advice.Best?.Agent);
        Assert.Contains("start Windsurf there", advice.Best!.How);
        Assert.StartsWith("No commit declares it yet", advice.Because);
        Assert.Equal(".windsurfrules", advice.BestPath);
    }
}
