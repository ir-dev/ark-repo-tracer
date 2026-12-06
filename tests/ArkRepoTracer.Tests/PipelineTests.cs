using System.Diagnostics;
using System.Text.Json;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Models;
using ArkRepoTracer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>
/// A repository the tests build themselves, commit by commit, and then run the three passes and the report over.
/// Needs <c>git</c> on the PATH.
/// </summary>
public abstract class GitFixture : IAsyncLifetime
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ark-rt-tests-" + Guid.NewGuid().ToString("N"));
    public string Dir => Path.Combine(Root, "repo");
    public DateTimeOffset Now { get; } = new(2024, 3, 10, 12, 0, 0, TimeSpan.Zero);

    public TraceReport Report { get; private set; } = null!;
    public RepoHistory History { get; private set; } = null!;
    public PatchFindings Patches { get; private set; } = null!;
    public HeadSnapshot Head { get; private set; } = null!;

    /// <summary>Writes the files and makes the commits.</summary>
    protected abstract void BuildHistory();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Dir);
        Git("init", "-q", "-b", "main");
        BuildHistory();

        var options = Options.Create(new TracerOptions { WorkPath = Root });
        var git = new GitRunner(options, new WorkspaceManager(options, NullLogger<WorkspaceManager>.Instance));

        History = await new HistoryReader(git).ReadAsync(Dir, (_, _) => { }, default);
        Patches = await new PatchScanner(git).ScanAsync(Dir, History.Commits.Count, TimeSpan.FromMinutes(1), (_, _) => { }, default);
        Head = await new HeadSnapshotReader(git).ReadAsync(Dir, Patches.Secrets.Select(s => s.Value).ToList(), 1024, (_, _) => { }, default);

        var repo = new RepoReferenceParser().Parse("acme/fixture").Repo!;
        var probe = new AccessProbe { State = AccessState.Public, Message = "", DefaultBranch = "main" };
        Report = new ReportBuilder(new TraceInputs(repo, probe, History, Patches, Head, null, Now)).Build();
    }

    public Task DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Task.CompletedTask;
    }

    protected void Write(string path, string content)
    {
        var full = Path.Combine(Dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    protected void Commit(string name, string email, string date, string message)
    {
        Git("add", "-A");
        Git(new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = name, ["GIT_AUTHOR_EMAIL"] = email, ["GIT_AUTHOR_DATE"] = date,
            ["GIT_COMMITTER_NAME"] = name, ["GIT_COMMITTER_EMAIL"] = email, ["GIT_COMMITTER_DATE"] = date,
        }, "commit", "-q", "--no-verify", "-m", message);
    }

    protected string Git(params string[] args) => Git(null, args);

    private string Git(Dictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        // The developer's own git settings (signing, hooks, templates) must not shape the fixture.
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        var nowhere = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        psi.Environment["GIT_CONFIG_GLOBAL"] = nowhere;
        foreach (var (k, v) in env ?? []) psi.Environment[k] = v;
        // Without a global config git still reads ~/.config/git/ignore, which on a developer's machine may well list
        // the agent files these fixtures commit on purpose.
        foreach (var a in (string[])["-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", "-c", "core.excludesFile=" + nowhere, .. args]) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {args[0]} failed: {error}");
        return output;
    }
}

/// <summary>
/// A small shop with a known history: two people, a leaked-then-removed token, a key that is still there, a revert
/// and a tag.
/// </summary>
public sealed class FixtureRepo : GitFixture
{
    public string BuriedToken { get; } = Fake.GitHubToken(31);
    public string LiveKey { get; } = Fake.StripeKey(32);

    protected override void BuildHistory()
    {
        Write("README.md", "# Fixture\n\nA small shop.\n");
        Write(".gitignore", "__pycache__/\n");
        Write("src/app.py", string.Join("\n", Enumerable.Range(1, 30).Select(i => $"def handler_{i}(request):\n    return {i}\n")));
        Commit("Ada Lovelace", "ada@example.org", "2024-01-02T09:00:00+00:00", "Initial commit");

        Write("src/settings.py", $"import os\n\n# TODO: load this from the environment\nAPI_TOKEN = \"{BuriedToken}\"\n");
        Commit("Ada Lovelace", "ada@example.org", "2024-01-05T10:00:00+00:00", "Add settings");

        Write("src/settings.py", "import os\n\n# TODO: load this from the environment\nAPI_TOKEN = os.environ[\"API_TOKEN\"]\n");
        Commit("ada", "ada@example.org", "2024-01-06T10:00:00+00:00", "Remove hard-coded token");

        Write("src/parser.py", "def parse(text):\n    return text.split(',')\n");
        Write("tests/test_parser.py", "from src.parser import parse\n\ndef test_parse():\n    assert parse('a,b') == ['a', 'b']\n");
        Commit("Grace Hopper", "grace@example.org", "2024-02-01T14:00:00+01:00", "feat: add parser\n\nSplits on commas for now. Quoting comes later. Refs #4");

        Write("src/parser.py", "def parse(text):\n    return text.split(';')\n");
        Commit("Grace Hopper", "grace@example.org", "2024-02-03T15:00:00+01:00", "wip");
        var bad = Git("rev-parse", "HEAD").Trim();

        Write("src/parser.py", "def parse(text):\n    return text.split(',')\n");
        Commit("Grace Hopper", "grace@example.org", "2024-02-03T15:20:00+01:00", $"Revert \"wip\"\n\nThis reverts commit {bad}.");

        Write("src/parser.py", "def parse(text):\n    if not text:\n        return []\n    return text.split(',')  # type: ignore\n");
        Write("tests/test_parser.py", "from src.parser import parse\n\ndef test_parse():\n    assert parse('a,b') == ['a', 'b']\n\ndef test_empty():\n    assert parse('') == []\n");
        Commit("Ada Lovelace", "ada@example.org", "2024-03-01T09:30:00+00:00", "fix: handle empty input");
        Git("tag", "v1.0.0");

        Write("deploy/billing.py", $"STRIPE_KEY = \"{LiveKey}\"\n");
        Commit("Ada Lovelace", "ada@example.org", "2024-03-05T09:30:00+00:00", "Add billing deploy settings");

    }
}

public class PipelineTests(FixtureRepo fx) : IClassFixture<FixtureRepo>
{
    private TraceReport R => fx.Report;

    [Fact]
    public void Every_commit_is_read_first_to_last()
    {
        Assert.Equal(8, fx.History.Commits.Count);
        Assert.Equal("Initial commit", fx.History.Commits[0].Subject);
        Assert.Equal("Add billing deploy settings", fx.History.Commits[^1].Subject);
        Assert.Equal(8, R.Overview.Commits);
        Assert.Equal(1, R.Overview.Tags);
        Assert.Equal("main", fx.History.DefaultBranch);
    }

    [Fact]
    public void Two_names_with_one_address_are_one_person()
    {
        Assert.Equal(2, R.People.TotalPeople);
        Assert.Equal(1, R.People.MergedIdentities);
        var ada = R.People.Contributors.Single(c => c.Name.StartsWith("Ada", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5, ada.Commits);
        Assert.Equal(3, R.People.Contributors.Single(c => c.Name == "Grace Hopper").Commits);
    }

    [Fact]
    public void A_token_deleted_long_ago_is_still_found_and_marked_as_buried()
    {
        var finding = Assert.Single(R.Security.Secrets, s => s.Rule == "github-token");

        Assert.False(finding.LiveAtHead);
        Assert.Equal("src/settings.py", finding.File);
        Assert.Equal("critical", finding.Severity);
        Assert.StartsWith("Ada", finding.Author);
        Assert.Matches(@"^S-\d{3}$", finding.Ref);
    }

    [Fact]
    public void A_key_still_in_the_code_is_marked_live_and_caps_the_score()
    {
        var finding = Assert.Single(R.Security.Secrets, s => s.Rule == "stripe-key");

        Assert.True(finding.LiveAtHead);
        Assert.Equal("deploy/billing.py", finding.File);
        Assert.True(R.Score.Overall <= 69, $"overall was {R.Score.Overall}");
        Assert.Equal(R.Score.RawOverall >= 69.5, R.Score.Capped);
        Assert.Contains(R.Score.Actions, a => a.Title.Contains("Revoke", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(R.Score.Dimensions.Single(d => d.Key == "security").Factors, f => f.Rule == ScoreRuleBook.LiveCredentials.Id && f.Points == -30);
    }

    [Fact]
    public void The_stored_report_holds_no_secret_and_no_whole_email_address()
    {
        var json = JsonSerializer.Serialize(R, ReportStore.Json);

        Assert.DoesNotContain(fx.BuriedToken, json);
        Assert.DoesNotContain(fx.LiveKey, json);
        Assert.DoesNotContain(fx.BuriedToken[8..24], json);
        Assert.DoesNotContain(fx.LiveKey[10..22], json);
        Assert.DoesNotContain("ada@example.org", json);
        Assert.DoesNotContain("grace@example.org", json);
        Assert.DoesNotContain(fx.Root, json);
    }

    [Fact]
    public void The_report_survives_a_round_trip_through_storage()
    {
        var json = JsonSerializer.Serialize(R, ReportStore.Json);

        var back = JsonSerializer.Deserialize<TraceReport>(json, ReportStore.Json)!;

        Assert.Equal(R.Score.Overall, back.Score.Overall);
        Assert.Equal(R.Security.Secrets.Count, back.Security.Secrets.Count);
        Assert.Equal(R.People.Contributors.Count, back.People.Contributors.Count);
        Assert.Equal(json, JsonSerializer.Serialize(back, ReportStore.Json));
    }

    [Fact]
    public void A_revert_is_tied_to_the_change_it_undid()
    {
        Assert.Equal(1, R.Reliability.Reverts);
        var revert = Assert.Single(R.Reliability.RevertList);
        Assert.Equal(0.3, revert.HoursToRevert!.Value, 1);   // twenty minutes, kept to one decimal
    }

    [Fact]
    public void Line_level_signals_are_counted_at_head_and_through_history()
    {
        Assert.Equal(1, R.Quality.Debt.Todo);
        Assert.True(R.Quality.Debt.AddedInHistory >= 1);
        Assert.Equal(1, R.Quality.Suppressions.AtHead);
        Assert.Equal(1, R.Quality.Tests.TestFiles);
    }

    [Fact]
    public void The_scorecard_is_complete_and_within_bounds()
    {
        Assert.Equal(8, R.Score.Dimensions.Count);
        Assert.Equal(ScoreRuleBook.Dimensions.Select(d => d.Key), R.Score.Dimensions.Select(d => d.Key));
        Assert.InRange(R.Score.Overall, 0, 100);
        Assert.All(R.Score.Dimensions, d => Assert.InRange(d.Score, 0, 100));
        Assert.All(R.Score.Dimensions, d => Assert.NotEmpty(d.Factors));
        Assert.Contains(R.Score.Grade, new[] { "A+", "A", "B", "C", "D", "F" });
        Assert.NotEmpty(R.Score.Verdict);
        Assert.NotEqual("high", R.Score.Confidence);
    }

    [Fact]
    public void The_score_is_reproducible_from_the_inputs_the_report_stores()
    {
        var s = R.Score;

        Assert.Equal(ScoreRuleBook.Version, s.RuleBook);
        Assert.NotNull(s.Inputs);
        Assert.Equal(JsonSerializer.Serialize(s, ReportStore.Json), JsonSerializer.Serialize(ScoreRuleBook.Score(s.Inputs!), ReportStore.Json));
        // Every rule leaves one outcome, in book order, and every factor names the rule that made it.
        Assert.All(s.Dimensions, d => Assert.Equal(ScoreRuleBook.Rules.Where(r => r.Dimension == d.Key).Select(r => r.Id), d.Rules.Select(o => o.Rule)));
        Assert.All(s.Dimensions.SelectMany(d => d.Factors), f => Assert.NotNull(ScoreRuleBook.Find(f.Rule!)));
    }

    [Fact]
    public void Footprint_is_read_from_the_clone_and_always_fully_measured()
    {
        var foot = R.Score.Dimensions.Single(d => d.Key == "footprint");

        Assert.Equal(1, foot.Coverage);
        Assert.Equal(foot.Weight, foot.Effective);
        Assert.Contains(foot.Factors, f => f.Rule == ScoreRuleBook.PackSize.Id);
        Assert.Contains(foot.Factors, f => f.Rule == ScoreRuleBook.HistoryOnlyLargeFiles.Id);
        // The fixture's history holds no blob of 100 KB or more, so nothing is left only in history.
        Assert.Equal(0, R.Score.Inputs!.HistoryOnlyBytes);
        Assert.Equal(R.Overview.PackSizeKb, R.Score.Inputs.PackSizeKb);
    }

    [Fact]
    public void Head_is_measured()
    {
        Assert.Equal(7, R.Overview.Files);
        Assert.Contains(R.Code.Languages, l => l.Name == "Python");
        Assert.Contains(R.Hygiene.Checklist, c => c.Key == "readme" && c.Present);
        Assert.Contains(R.Hygiene.Checklist, c => c.Key == "license" && !c.Present);
        Assert.Contains(R.Hygiene.Checklist, c => c.Key == "tests" && c.Present);
    }

    [Fact]
    public void The_same_history_always_gives_the_same_report()
    {
        var repo = new RepoReferenceParser().Parse("acme/fixture").Repo!;
        var probe = new AccessProbe { State = AccessState.Public, Message = "", DefaultBranch = "main" };

        var again = new ReportBuilder(new TraceInputs(repo, probe, fx.History, fx.Patches, fx.Head, null, fx.Now)).Build();

        Assert.Equal(JsonSerializer.Serialize(R, ReportStore.Json), JsonSerializer.Serialize(again, ReportStore.Json));
    }
}
