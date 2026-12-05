using System.Text.Json;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Tests;

/// <summary>The rule book, one commit at a time: what counts as an AI agent's work, and what must not.</summary>
public class AiRuleBookTests
{
    private static AiAttribution? Verdict(string author, string email, string subject = "Add parser", string body = "", string? committer = null, string? committerEmail = null) =>
        new AiContributionService().Attribute(author, email, committer ?? author, committerEmail ?? email, subject, body);

    [Theory]
    [InlineData("copilot-swe-agent[bot]", "198982749+Copilot@users.noreply.github.com", "GitHub Copilot")]
    [InlineData("devin-ai-integration[bot]", "158243242+devin-ai-integration[bot]@users.noreply.github.com", "Devin")]
    [InlineData("Cursor Agent", "cursoragent@cursor.com", "Cursor")]
    [InlineData("claude[bot]", "209825114+claude[bot]@users.noreply.github.com", "Claude Code")]
    [InlineData("openhands", "openhands@all-hands.dev", "OpenHands")]
    [InlineData("google-labs-jules[bot]", "161369871+google-labs-jules[bot]@users.noreply.github.com", "Jules")]
    [InlineData("Grace Hopper (aider)", "grace@example.org", "Aider")]
    public void An_agent_that_authors_the_commit_is_recognised_by_its_identity(string name, string email, string agent)
    {
        var verdict = Verdict(name, email);

        Assert.NotNull(verdict);
        Assert.Equal(agent, verdict.Agent);
        Assert.Equal(AiSignal.Author, verdict.Signal);
        Assert.StartsWith("author.", verdict.Rule);
    }

    [Theory]
    [InlineData("Co-Authored-By: Claude <noreply@anthropic.com>", "Claude Code", null)]
    [InlineData("Co-Authored-By: Claude Opus 4.5 <noreply@anthropic.com>", "Claude Code", "Claude Opus 4.5")]
    [InlineData("Co-authored-by: Copilot <175728472+Copilot@users.noreply.github.com>", "GitHub Copilot", null)]
    [InlineData("Co-authored-by: Cursor Agent <cursoragent@cursor.com>", "Cursor", null)]
    [InlineData("Co-authored-by: aider (gpt-4o) <aider@aider.chat>", "Aider", "aider (gpt-4o)")]
    [InlineData("Co-authored-by: Amp <amp@ampcode.com>", "Amp", null)]
    [InlineData("co-authored-by: openhands <openhands@all-hands.dev>", "OpenHands", null)]
    public void A_trailer_that_names_an_agent_counts(string trailer, string agent, string? variant)
    {
        var verdict = Verdict("Ada Lovelace", "ada@example.org", body: "Splits on commas.\n\n" + trailer);

        Assert.NotNull(verdict);
        Assert.Equal(agent, verdict.Agent);
        Assert.Equal(AiSignal.Trailer, verdict.Signal);
        Assert.Equal(variant, verdict.Variant);
    }

    [Theory]
    [InlineData("Add parser", "Body.\n\n\U0001F916 Generated with [Claude Code](https://claude.com/claude-code)", "Claude Code", "message.claude-code")]
    [InlineData("aider: add a parser", "", "Aider", "message.aider")]
    [InlineData("Add parser", "Amp-Thread-ID: https://ampcode.com/threads/T-123", "Amp", "message.amp-thread")]
    [InlineData("Add parser", "Replit-Commit-Author: Agent\nReplit-Commit-Session-Id: abc", "Replit Agent", "message.replit")]
    [InlineData("Add parser (#12)", "Link to Devin run: https://app.devin.ai/sessions/abc123", "Devin", "message.devin-session")]
    public void A_marker_the_agent_writes_into_the_message_counts(string subject, string body, string agent, string rule)
    {
        var verdict = Verdict("Ada Lovelace", "ada@example.org", subject, body);

        Assert.NotNull(verdict);
        Assert.Equal(agent, verdict.Agent);
        Assert.Equal(AiSignal.Message, verdict.Signal);
        Assert.Equal(rule, verdict.Rule);
    }

    [Theory]
    [InlineData("Claude Dupont", "claude.dupont@example.org", "Add parser", "")]
    [InlineData("Devin Carter", "devin@example.org", "Add parser", "Co-authored-by: Jules Verne <jules@example.org>")]
    [InlineData("Ada Lovelace", "ada@example.org", "Add parser", "Co-authored-by: Claude <claude@example.org>")]
    [InlineData("Ada Lovelace", "ada@example.org", "Add Copilot instructions and a Claude prompt", "We now document how to use Cursor and Codex here.")]
    [InlineData("Ada Lovelace", "ada@example.org", "Refactor the aider: prefix handling", "Reviewed-by: Grace Hopper <grace@example.org>")]
    [InlineData("dependabot[bot]", "49699333+dependabot[bot]@users.noreply.github.com", "Bump lodash from 4.17.20 to 4.17.21", "Signed-off-by: dependabot[bot] <support@github.com>")]
    public void A_person_who_shares_a_name_with_an_agent_or_only_mentions_one_is_not_counted(string name, string email, string subject, string body)
    {
        Assert.Null(Verdict(name, email, subject, body));
    }

    [Theory]
    [InlineData("AI-assisted-by: SomeNewTool v2", "SomeNewTool v2")]
    [InlineData("Assisted-by: SomeNewTool:model-2 coccinelle sparse", "SomeNewTool:model-2 coccinelle sparse")]
    [InlineData("Generated-by: an LLM, then edited by hand", "an LLM, then edited by hand")]
    [InlineData("assisted-by: ChatGPT", "ChatGPT")]
    [InlineData("Generated-by: AI", "AI")]
    public void A_disclosure_of_ai_help_counts_even_when_the_tool_is_not_in_the_rule_book(string trailer, string variant)
    {
        var verdict = Verdict("Ada Lovelace", "ada@example.org", body: "Splits on commas.\n\n" + trailer);

        Assert.NotNull(verdict);
        Assert.Equal(AiContributionService.DisclosedRule.Id, verdict.Rule);
        Assert.Equal(AiSignal.Trailer, verdict.Signal);
        Assert.Equal(variant, verdict.Variant);
    }

    [Theory]
    [InlineData("Assisted-by: Grace Hopper <grace@example.org>")]
    [InlineData("Assisted-by: Grace Hopper")]
    [InlineData("Generated-by: scripts/update-deps.sh")]
    [InlineData("Generated-by: scripts/gen.py:12")]
    [InlineData("Generated-by: make regen")]
    [InlineData("Assisted-by: Ai Weiwei")]
    [InlineData("Assisted-by: The AI Team <ai-team@example.org>")]
    [InlineData("Helped-by: An LLM")]
    public void The_same_trailers_thanking_a_person_or_naming_a_script_do_not_count(string trailer)
    {
        Assert.Null(Verdict("Ada Lovelace", "ada@example.org", body: "Splits on commas.\n\n" + trailer));
    }

    [Fact]
    public void The_author_outranks_a_trailer_and_a_trailer_outranks_a_marker()
    {
        var both = "Generated with [Claude Code](https://claude.com/claude-code)\n\nCo-authored-by: aider (gpt-4o) <aider@aider.chat>";

        Assert.Equal("Cursor", Verdict("Cursor Agent", "cursoragent@cursor.com", body: both)!.Agent);
        Assert.Equal("Aider", Verdict("Ada Lovelace", "ada@example.org", body: both)!.Agent);
    }

    [Fact]
    public void An_agent_that_only_committed_someone_elses_work_still_counts_as_the_committer()
    {
        var verdict = Verdict("Ada Lovelace", "ada@example.org", committer: "Cursor Agent", committerEmail: "cursoragent@cursor.com");

        Assert.Equal("Cursor", verdict!.Agent);
    }

    [Theory]
    [InlineData("CLAUDE.md", "Claude Code", "instructions")]
    [InlineData("services/api/CLAUDE.md", "Claude Code", "instructions")]
    [InlineData(".claude/settings.json", "Claude Code", "settings")]
    [InlineData(".claude/settings.local.json", "Claude Code", "local")]
    [InlineData("AGENTS.md", "Shared agent instructions", "instructions")]
    [InlineData(".github/copilot-instructions.md", "GitHub Copilot", "instructions")]
    [InlineData(".cursor/rules/style.mdc", "Cursor", "instructions")]
    [InlineData(".cursorrules", "Cursor", "instructions")]
    [InlineData(".aider.chat.history.md", "Aider", "local")]
    [InlineData(".aider.conf.yml", "Aider", "settings")]
    [InlineData(".windsurfrules", "Windsurf", "instructions")]
    [InlineData("GEMINI.md", "Gemini", "instructions")]
    public void Agent_files_are_recognised_as_set_up(string path, string agent, string kind)
    {
        var rule = AiContributionService.ToolingFor(path);

        Assert.NotNull(rule);
        Assert.Equal(agent, rule.Agent);
        Assert.Equal(kind, rule.Kind);
    }

    [Theory]
    [InlineData("src/claude.py")]
    [InlineData("docs/agents.md.bak")]
    [InlineData("src/cursor/rules.cs")]
    [InlineData("README.md")]
    [InlineData("claude/settings.json")]
    public void Ordinary_files_are_not_agent_files(string path)
    {
        Assert.Null(AiContributionService.ToolingFor(path));
    }

    [Fact]
    public void Every_rule_has_a_unique_id_a_reason_and_a_pattern_that_compiles()
    {
        var rules = AiContributionService.Rules;

        Assert.Equal(rules.Count, rules.Select(r => r.Id).Distinct().Count());
        Assert.All(rules, r => Assert.False(string.IsNullOrWhiteSpace(r.Because)));
        Assert.All(rules, r => Assert.False(r.Regex.IsMatch("")));
        Assert.False(AiContributionService.DisclosedRule.Regex.IsMatch(""));
        Assert.All(rules.Where(r => r.Signal == AiSignal.Tooling), r => Assert.Contains(r.Kind, new[] { "instructions", "settings", "workflow", "local" }));
    }

    [Fact]
    public void A_huge_message_is_read_without_slowing_down()
    {
        var body = new string('a', 2_000_000) + "\nCo-authored-by: Claude <noreply@anthropic.com>";

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var verdict = Verdict("Ada Lovelace", "ada@example.org", body: body);

        Assert.Equal("Claude Code", verdict!.Agent);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
    }
}

/// <summary>
/// Ten commits: five by two people alone, three co-authored with Claude Code, one with Aider's marker, and one made by
/// the Copilot coding agent under its own account. Agent files sit beside the code.
/// </summary>
public sealed class AiFixtureRepo : GitFixture
{
    public string LeakedByAgent { get; } = Fake.GitHubToken(44);

    private static string Lines(string prefix, int n) => string.Join("\n", Enumerable.Range(1, n).Select(i => $"def {prefix}_{i}():\n    return {i}")) + "\n";

    protected override void BuildHistory()
    {
        const string claude = "\n\n\U0001F916 Generated with [Claude Code](https://claude.com/claude-code)\n\nCo-Authored-By: Claude Opus 4.5 <noreply@anthropic.com>";

        Write("README.md", "# AI fixture\n");
        Write("src/core.py", Lines("core", 20));                                        // 40 lines by a person
        Commit("Ada Lovelace", "ada@example.org", "2024-01-02T09:00:00+00:00", "Initial commit");

        Write("src/billing.py", Lines("bill", 30));                                     // 60 lines with Claude
        Commit("Ada Lovelace", "ada@example.org", "2024-01-10T09:00:00+00:00", "feat: add billing" + claude);

        Write("src/core.py", Lines("core", 30));                                        // +20 lines by a person
        Commit("Grace Hopper", "grace@example.org", "2024-01-12T09:00:00+00:00", "Extend the core");

        Write("CLAUDE.md", "Run the tests with pytest.\n");
        Write(".claude/settings.local.json", "{}\n");
        Commit("Ada Lovelace", "ada@example.org", "2024-01-15T09:00:00+00:00", "Add agent instructions");

        Write("src/reports.py", Lines("report", 40));                                   // 80 lines with Claude
        Write("tests/test_reports.py", "from src.reports import report_1\n\ndef test_report():\n    assert report_1() == 1\n");
        Commit("Ada Lovelace", "ada@example.org", "2024-02-01T09:00:00+00:00", "feat: add reports" + claude);

        Write("src/export.py", Lines("export", 10));                                    // 20 lines by the Copilot agent
        Commit("copilot-swe-agent[bot]", "198982749+Copilot@users.noreply.github.com", "2024-02-05T09:00:00+00:00", "Add export helpers");

        Write("src/core.py", Lines("core", 30) + "\n# checked\n");
        Commit("Grace Hopper", "grace@example.org", "2024-02-10T09:00:00+00:00", "Note that the core was checked");

        Write("src/billing.py", Lines("bill", 30) + $"\nGITHUB_TOKEN = \"{LeakedByAgent}\"\n");
        Commit("Ada Lovelace", "ada@example.org", "2024-02-20T09:00:00+00:00", "fix: billing reads its token" + claude);

        Write("src/util.py", Lines("util", 5));
        Commit("Grace Hopper", "grace@example.org", "2024-02-25T09:00:00+00:00", "aider: add small utilities");

        Write("docs/notes.md", "Some notes.\n");
        Commit("Grace Hopper", "grace@example.org", "2024-03-01T09:00:00+00:00", "Add notes");
    }
}

public class AiContributionPipelineTests(AiFixtureRepo fx) : IClassFixture<AiFixtureRepo>
{
    private AiSection Ai => fx.Report.Ai;

    [Fact]
    public void Commits_that_declare_an_agent_are_counted_and_the_rest_are_not()
    {
        Assert.Equal(10, Ai.CommitsConsidered);
        Assert.Equal(5, Ai.Commits);
        Assert.Equal(50, Ai.CommitPct);
        Assert.Equal(1, Ai.AgentAuthored);
        Assert.Equal(3, Ai.CoAuthored);
        Assert.Equal(1, Ai.MessageMarked);
    }

    [Fact]
    public void Each_agent_is_listed_with_how_it_is_known()
    {
        Assert.Equal(["Claude Code", "Aider", "GitHub Copilot"], Ai.Agents.OrderByDescending(a => a.Commits).ThenBy(a => a.Agent).Select(a => a.Agent));
        var claude = Ai.Agents.Single(a => a.Agent == "Claude Code");
        Assert.Equal(3, claude.Commits);
        Assert.Equal(3, claude.CoAuthored);
        Assert.Contains(claude.Variants, v => v.StartsWith("Claude Opus 4.5", StringComparison.Ordinal));
        Assert.Equal(1, Ai.Agents.Single(a => a.Agent == "GitHub Copilot").Authored);
        Assert.Equal(2, Ai.PeopleUsing);
    }

    [Fact]
    public void An_agents_own_account_is_not_counted_as_a_person()
    {
        Assert.Equal(2, fx.Report.People.TotalPeople);
        Assert.Contains(fx.Report.People.Contributors, c => c.IsBot && c.Name.StartsWith("copilot-swe-agent", StringComparison.Ordinal));
        Assert.Equal(3, fx.Report.People.Contributors.Single(c => c.Name == "Ada Lovelace").AiCommits);
    }

    [Fact]
    public void The_share_of_lines_follows_the_formula_in_the_rule_book()
    {
        // AI-declared commits added billing (60), reports (80) and its test (4), export (20), the token line (2), util (10).
        // People added the README (1), core (40 + 20 + 2), the agent files (2) and the notes (1).
        Assert.Equal(176, Ai.LinesAdded);
        Assert.Equal(242, Ai.LinesConsidered);
        Assert.Equal(Math.Round(100.0 * 176 / 242, 1), Ai.LinePct);
    }

    [Fact]
    public void The_share_of_todays_code_is_estimated_file_by_file()
    {
        // Source and test files at HEAD: core (62 lines, all a person's), and five files that only AI-declared commits wrote.
        var aiLines = 62 + 80 + 4 + 20 + 10;
        Assert.Equal(aiLines + 62, Ai.HeadLinesConsidered);
        Assert.Equal(aiLines, Ai.HeadLines);
        Assert.Equal("dominant", Ai.Level);
        Assert.Equal("src/reports.py", Ai.Files[0].Path);
        Assert.Equal(100, Ai.Files[0].AiPct);
        Assert.DoesNotContain(Ai.Files, f => f.Path == "src/core.py");
    }

    [Fact]
    public void Agent_files_are_reported_as_set_up_and_do_not_make_a_commit_count()
    {
        Assert.True(Ai.HasInstructions);
        Assert.Contains(Ai.Tooling, t => t is { Path: "CLAUDE.md", Kind: "instructions", AtHead: true });
        Assert.Contains(Ai.Tooling, t => t is { Path: ".claude/settings.local.json", Kind: "local" });
        Assert.DoesNotContain(Ai.Examples, e => e.Subject == "Add agent instructions");
    }

    [Fact]
    public void Every_counted_commit_names_the_rule_that_counted_it()
    {
        Assert.Equal(5, Ai.Examples.Count);
        Assert.All(Ai.Examples, e => Assert.NotNull(AiContributionService.Rule(e.Rule)));
        Assert.Equal(Ai.Commits, Ai.RulesFired.Sum(r => r.Commits));
        Assert.Contains(Ai.RulesFired, r => r is { Rule: "trailer.claude", Commits: 3 });
        Assert.Contains(Ai.RulesFired, r => r is { Rule: "author.copilot-agent", Commits: 1 });
        Assert.Contains(Ai.RulesFired, r => r is { Rule: "message.aider", Commits: 1 });
    }

    [Fact]
    public void A_small_sample_is_compared_in_figures_and_called_neither_better_nor_worse()
    {
        Assert.False(Ai.ComparisonReliable);
        Assert.All(Ai.Comparison.Where(c => c.Key != "secrets"), c => Assert.Equal("neutral", c.Tone));
        var secrets = Ai.Comparison.Single(c => c.Key == "secrets");
        Assert.Equal(1, secrets.Ai);
        Assert.Equal("warn", secrets.Tone);
        Assert.Equal(1, Ai.SecretsIntroduced);
    }

    [Fact]
    public void An_agent_commit_straight_on_the_default_branch_is_noticed()
    {
        Assert.Equal(1, Ai.AgentDirectCommits);
    }

    [Fact]
    public void The_method_and_its_limits_travel_with_the_report()
    {
        Assert.Equal(AiContributionService.RuleBookVersion, Ai.RuleBookVersion);
        Assert.Equal(AiContributionService.Method, Ai.Method);
        Assert.NotEmpty(Ai.Limits);
        Assert.Contains("At least 50% of commits", Ai.Headline);

        var json = JsonSerializer.Serialize(fx.Report, ReportStore.Json);
        Assert.DoesNotContain(fx.LeakedByAgent, json);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<TraceReport>(json, ReportStore.Json), ReportStore.Json));
    }

    [Fact]
    public void Recommendations_follow_from_what_the_agents_did()
    {
        var keys = fx.Report.Recommendations.Items.Select(i => i.Key).ToList();

        Assert.Contains("ai-secrets", keys);
        Assert.Contains("ai-local-settings", keys);
        Assert.Contains("ai-review-gate", keys);
        Assert.Contains("ai-ownership", keys);
        Assert.DoesNotContain("ai-instructions", keys);   // CLAUDE.md is there
        Assert.DoesNotContain("ai-disclosure", keys);     // commits do declare their agents
    }
}

public class AiContributionWithoutAgentsTests(FixtureRepo fx) : IClassFixture<FixtureRepo>
{
    [Fact]
    public void A_history_with_no_declared_agent_says_so_and_says_what_that_does_not_prove()
    {
        var ai = fx.Report.Ai;

        Assert.Equal("none", ai.Level);
        Assert.Equal(0, ai.Commits);
        Assert.Equal(8, ai.CommitsConsidered);
        Assert.Empty(ai.Agents);
        Assert.Empty(ai.Comparison);
        Assert.Contains("not proof", ai.Headline);
        Assert.DoesNotContain(fx.Report.Recommendations.Items, i => i.Category == "ai");
    }
}
