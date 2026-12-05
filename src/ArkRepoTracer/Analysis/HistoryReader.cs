using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Analysis;

/// <summary>
/// Pass one: every commit reachable from any branch or tag, oldest first, with the lines each one added and removed
/// per file. One streaming <c>git log</c>, one <c>cat-file</c> for signatures, and a handful of ref listings.
/// </summary>
public sealed partial class HistoryReader
{
    private readonly GitRunner _git;

    public HistoryReader(GitRunner git) => _git = git;

    private const string Format = "%x01%H%x1f%P%x1f%aN%x1f%aE%x1f%aI%x1f%cN%x1f%cE%x1f%cI%x1f%s%x1f%b%x02";

    public async Task<RepoHistory> ReadAsync(string repo, Action<int, int> progress, CancellationToken ct)
    {
        var history = new RepoHistory();
        var ai = new AiContributionService();   // decides which commits declare an AI agent; every rule is in that file

        // HEAD: the default branch. A bare clone can point HEAD at a branch that does not exist; fall back to the newest one.
        var head = await _git.RunAsync(repo, ["rev-parse", "--verify", "-q", "HEAD^{commit}"], ct: ct);
        if (!head.Ok)
        {
            var newest = await _git.RunAsync(repo, ["for-each-ref", "--sort=-committerdate", "--count=1", "--format=%(refname)", "refs/heads"], ct: ct);
            var name = newest.StdOut.Trim();
            if (name.Length == 0) throw new TraceException("The repository has no commits to trace.");
            await _git.RunAsync(repo, ["symbolic-ref", "HEAD", name], ct: ct);
            head = await _git.RunAsync(repo, ["rev-parse", "--verify", "-q", "HEAD^{commit}"], ct: ct);
        }
        history.HeadSha = head.StdOut.Trim();
        history.DefaultBranch = (await _git.RunAsync(repo, ["symbolic-ref", "--short", "-q", "HEAD"], ct: ct)).StdOut.Trim();

        var count = await _git.RunAsync(repo, ["rev-list", "--all", "--count"], ct: ct);
        _ = int.TryParse(count.StdOut.Trim(), out var total);

        await Task.Run(() => ReadLog(repo, history, total, ai, progress, ct), ct);
        if (history.Commits.Count == 0) throw new TraceException("The repository has no commits to trace.");

        await Task.Run(() => ReadSignatures(repo, history, ct), ct);

        var onDefault = await _git.RunAsync(repo, ["rev-list", "HEAD"], timeout: TimeSpan.FromMinutes(10), ct: ct, maxOutputChars: 512 * 1024 * 1024);
        foreach (var line in onDefault.StdOut.AsSpan().EnumerateLines())
            if (line.Length >= 40 && history.BySha.TryGetValue(line.ToString(), out var c)) c.OnDefault = true;

        await ReadRefsAsync(repo, history, ct);

        var pack = await _git.RunAsync(repo, ["count-objects", "-v"], ct: ct);
        foreach (var line in pack.StdOut.Split('\n'))
            if (line.StartsWith("size-pack:", StringComparison.Ordinal) && long.TryParse(line[10..].Trim(), out var kb)) history.PackSizeKb = kb;

        ResolveIdentities(history, ai);
        foreach (var commit in history.Commits) CommitClassifier.Classify(commit);
        return history;
    }

    private void ReadLog(string repo, RepoHistory history, int total, AiContributionService ai, Action<int, int> progress, CancellationToken ct)
    {
        using var stream = _git.Stream(repo,
            ["log", "--all", "--reverse", "--date-order", "-z", "--numstat", "-M", "--no-color", "--no-ext-diff", $"--format={Format}"]);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);   // interning: the same path recurs in thousands of commits
        string Intern(string p) => paths.TryGetValue(p, out var s) ? s : paths[p] = p;

        foreach (var record in Records(stream.Output, '\x01'))
        {
            if (ct.IsCancellationRequested) { stream.Stop(); ct.ThrowIfCancellationRequested(); }
            var split = record.IndexOf('\x02');
            if (split < 0) continue;
            var f = record[..split].Split('\x1f');
            if (f.Length < 10 || f[0].Length < 40) continue;

            var body = f.Length == 10 ? f[9] : string.Join('\x1f', f.Skip(9));
            var commit = new CommitInfo
            {
                Sha = f[0],
                Parents = f[1].Length == 0 ? [] : f[1].Split(' '),
                AuthorName = f[2].Trim(),
                AuthorEmail = f[3].Trim(),
                AuthorDate = ParseDate(f[4]),
                CommitterName = f[5].Trim(),
                CommitterEmail = f[6].Trim(),
                CommitDate = ParseDate(f[7]),
                Subject = f[8].Length > 300 ? f[8][..300] : f[8],
                BodyLength = body.Trim().Length,
            };
            if (commit.AuthorDate == default) commit.AuthorDate = commit.CommitDate;
            ReadBody(commit, body);
            commit.Ai = ai.Attribute(commit.AuthorName, commit.AuthorEmail, commit.CommitterName, commit.CommitterEmail, commit.Subject, body);

            var stats = record.AsSpan(split + 1);
            if (stats.Length > 2)
            {
                var files = new List<FileChange>();
                var tokens = record[(split + 1)..].Split('\0');
                for (var i = 0; i < tokens.Length; i++)
                {
                    var tok = tokens[i].TrimStart('\n');
                    if (tok.Length == 0) continue;
                    var parts = tok.Split('\t', 3);
                    if (parts.Length < 3) continue;
                    var binary = parts[0] == "-";
                    _ = int.TryParse(parts[0], out var added);
                    _ = int.TryParse(parts[1], out var deleted);
                    string path;
                    string? old = null;
                    if (parts[2].Length == 0 && i + 2 < tokens.Length) { old = Intern(tokens[++i]); path = tokens[++i]; }
                    else path = parts[2];
                    files.Add(new FileChange(Intern(path), added, deleted, binary, old));
                    commit.Added += added;
                    commit.Deleted += deleted;
                }
                commit.Files = files.ToArray();
            }

            history.Commits.Add(commit);
            history.BySha[commit.Sha] = commit;
            if (history.Commits.Count % 500 == 0) progress(history.Commits.Count, total);
        }
        progress(history.Commits.Count, Math.Max(total, history.Commits.Count));
    }

    private static void ReadBody(CommitInfo commit, string body)
    {
        var text = commit.Subject + "\n" + body;
        commit.HasIssueRef = IssueRef().IsMatch(text);
        commit.HasPrRef = PrRef().IsMatch(commit.Subject);
        var revert = RevertRef().Match(body);
        if (revert.Success) commit.RevertsSha = revert.Groups[1].Value.ToLowerInvariant();
        if (body.Contains("o-authored-by", StringComparison.OrdinalIgnoreCase))
            commit.CoAuthors = CoAuthor().Matches(body).Select(m => m.Groups[2].Value.Trim().ToLowerInvariant()).Distinct().ToArray();
    }

    private static DateTimeOffset ParseDate(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is > 1970 and < 2200 ? d : default;

    /// <summary>Splits a stream into records that each begin with <paramref name="start"/>.</summary>
    internal static IEnumerable<string> Records(TextReader reader, char start)
    {
        var sb = new StringBuilder();
        var buffer = new char[128 * 1024];
        var open = false;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            var pos = 0;
            while (pos < read)
            {
                var i = Array.IndexOf(buffer, start, pos, read - pos);
                if (i < 0) { if (open) sb.Append(buffer, pos, read - pos); break; }
                if (open)
                {
                    sb.Append(buffer, pos, i - pos);
                    yield return sb.ToString();
                    sb.Clear();
                }
                open = true;
                pos = i + 1;
            }
        }
        if (open && sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>Reads each raw commit object once to see whether it carries a signature, and of which kind.</summary>
    private void ReadSignatures(string repo, RepoHistory history, CancellationToken ct)
    {
        using var stream = _git.Stream(repo, ["cat-file", "--batch"], withStdin: true);
        var writer = Task.Run(() =>
        {
            try
            {
                foreach (var c in history.Commits) stream.Input.Write(c.Sha + "\n");
                stream.Input.Close();
            }
            catch (IOException) { }
        }, ct);

        using var raw = new BufferedStream(stream.RawOutput, 256 * 1024);
        var buffer = new byte[64 * 1024];
        var header = new byte[128];
        while (true)
        {
            if (ct.IsCancellationRequested) { stream.Stop(); ct.ThrowIfCancellationRequested(); }
            var n = 0;
            int b;
            while ((b = raw.ReadByte()) >= 0 && b != '\n' && n < header.Length) header[n++] = (byte)b;
            if (b < 0) break;
            var parts = Encoding.ASCII.GetString(header, 0, n).Split(' ');
            if (parts.Length < 3 || !int.TryParse(parts[2], out var size)) continue;   // "<sha> missing"

            if (buffer.Length < size + 1) buffer = new byte[size + 1];
            raw.ReadExactly(buffer, 0, size + 1);
            if (!history.BySha.TryGetValue(parts[0], out var commit)) continue;

            var content = buffer.AsSpan(0, size);
            var end = content.IndexOf("\n\n"u8);
            var headers = end < 0 ? content : content[..end];
            var sig = headers.IndexOf("\ngpgsig"u8);
            if (sig < 0) continue;
            var tail = headers[sig..];
            commit.Signature = tail.IndexOf("BEGIN SSH SIGNATURE"u8) >= 0 ? 'S'
                : tail.IndexOf("BEGIN SIGNED MESSAGE"u8) >= 0 ? 'X' : 'G';
        }
        writer.Wait(ct);
    }

    private async Task ReadRefsAsync(string repo, RepoHistory history, CancellationToken ct)
    {
        var merged = await _git.RunAsync(repo, ["for-each-ref", "--merged", "HEAD", "--format=%(refname:short)", "refs/heads"], ct: ct);
        var mergedSet = merged.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        var heads = await _git.RunAsync(repo,
            ["for-each-ref", "--format=%(refname:short)%09%(objectname)%09%(committerdate:iso-strict)%09%(authorname)", "refs/heads"], ct: ct);
        foreach (var line in heads.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Split('\t');
            if (p.Length < 4) continue;
            history.Branches.Add(new BranchRef(p[0], p[1], ParseDate(p[2]), p[3], mergedSet.Contains(p[0])));
        }

        var tags = await _git.RunAsync(repo,
            ["for-each-ref", "--sort=creatordate", "--format=%(refname:short)%09%(creatordate:iso-strict)%09%(objectname)%09%(*objectname)", "refs/tags"], ct: ct);
        foreach (var line in tags.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Split('\t');
            if (p.Length < 3) continue;
            var date = ParseDate(p[1]);
            if (date == default) continue;
            history.Tags.Add(new TagRef(p[0], date, p.Length > 3 && p[3].Length > 0 ? p[3] : p[2]));
        }
    }

    // ---------- identities ----------

    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "root", "admin", "administrator", "unknown", "user", "developer", "dev", "ubuntu", "none", "nobody", "git", "me", "test", "name", "your name",
    };

    private static void ResolveIdentities(RepoHistory history, AiContributionService ai)
    {
        // Union-find over every (name, e-mail) pair: two pairs are the same person when they share an address,
        // a GitHub login (from a noreply address) or a full name.
        var parent = new List<int>();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }

        var pairIds = new Dictionary<(string, string), int>();
        var keyOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var pairCommits = new List<int>();
        var pairs = new List<(string Name, string Email)>();

        int PairId(string name, string email)
        {
            var key = (name.ToLowerInvariant(), email.ToLowerInvariant());
            if (pairIds.TryGetValue(key, out var id)) return id;
            id = parent.Count;
            parent.Add(id);
            pairIds[key] = id;
            pairs.Add((name, email));
            pairCommits.Add(0);

            void Link(string k) { if (keyOwner.TryGetValue(k, out var other)) Union(id, other); else keyOwner[k] = id; }
            var mail = email.ToLowerInvariant();
            var noreply = NoReply().Match(mail);
            if (noreply.Success) Link("gh:" + noreply.Groups[1].Value);
            else if (mail.Contains('@') && !mail.EndsWith("@localhost") && !mail.EndsWith(".local") && !mail.EndsWith(".(none)") &&
                     !mail.StartsWith("root@") && !mail.StartsWith("unknown@") && !mail.StartsWith("none@") && !mail.StartsWith("you@example"))
                Link("mail:" + mail);
            var plain = name.Trim();
            if (plain.Length >= 5 && plain.Contains(' ') && !GenericNames.Contains(plain)) Link("name:" + Regex.Replace(plain, @"\s+", " "));
            return id;
        }

        var commitPair = new int[history.Commits.Count];
        for (var i = 0; i < history.Commits.Count; i++)
        {
            var c = history.Commits[i];
            commitPair[i] = PairId(c.AuthorName, c.AuthorEmail);
            pairCommits[commitPair[i]]++;
        }

        var byRoot = new Dictionary<int, Identity>();
        for (var p = 0; p < pairs.Count; p++)
        {
            var root = Find(p);
            if (!byRoot.TryGetValue(root, out var who))
            {
                who = new Identity { Id = byRoot.Count };
                byRoot[root] = who;
                history.People.Add(who);
            }
            if (pairs[p].Name.Length > 0) who.Names.Add(pairs[p].Name);
            if (pairs[p].Email.Length > 0) who.Emails.Add(pairs[p].Email);
        }
        // The most-used name and the most-used real address represent the person.
        foreach (var group in Enumerable.Range(0, pairs.Count).GroupBy(Find))
        {
            var who = byRoot[group.Key];
            var ordered = group.OrderByDescending(p => pairCommits[p]).ToList();
            who.Name = ordered.Select(p => pairs[p].Name).FirstOrDefault(n => n.Contains(' ') && n.Length > 0)
                       ?? ordered.Select(p => pairs[p].Name).FirstOrDefault(n => n.Length > 0) ?? "(no name)";
            who.Email = ordered.Select(p => pairs[p].Email).FirstOrDefault(e => e.Length > 0 && !e.Contains("noreply", StringComparison.OrdinalIgnoreCase))
                        ?? ordered.Select(p => pairs[p].Email).FirstOrDefault(e => e.Length > 0) ?? "";
            who.IsBot = who.Names.Any(n => Bot().IsMatch(n)) || who.Emails.Any(e => e.Contains("[bot]", StringComparison.OrdinalIgnoreCase)) ||
                        group.Any(p => ai.IsAgentAccount(pairs[p].Name, pairs[p].Email));   // an AI agent's own account is not a person
        }
        for (var i = 0; i < history.Commits.Count; i++) history.Commits[i].Who = byRoot[Find(commitPair[i])];
        history.MergedIdentities = pairs.Count - history.People.Count;
    }

    [GeneratedRegex(@"(?:^|[\s(\[])(?:#\d+|[A-Z][A-Z0-9]{1,9}-\d+|GH-\d+)\b|\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s+#\d+", RegexOptions.IgnoreCase)]
    private static partial Regex IssueRef();
    [GeneratedRegex(@"^Merge pull request #\d+|^Merged PR \d+|\(#\d+\)\s*$|^Merge branch .+ into |See merge request .+!\d+|\(!\d+\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PrRef();
    [GeneratedRegex(@"This reverts commit ([0-9a-f]{7,40})", RegexOptions.IgnoreCase)]
    private static partial Regex RevertRef();
    [GeneratedRegex(@"^Co-authored-by:\s*(.*?)\s*<([^>]+)>", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex CoAuthor();
    [GeneratedRegex(@"^(?:\d+\+)?([^@+]+)@users\.noreply\.github\.com$")]
    private static partial Regex NoReply();
    [GeneratedRegex(@"\[bot\]|-bot$|^bot-|\bbot\b|dependabot|renovate|greenkeeper|^bors$|k8s-ci-robot|github-actions|semantic-release|mergify|weblate|crowdin|imgbot|allcontributors|snyk-|codecov|pre-commit-ci|gitlab-bot|azure-pipelines|copilot|^devin|jenkins|travis|circleci", RegexOptions.IgnoreCase)]
    private static partial Regex Bot();
}

public sealed class TraceException(string message) : Exception(message);

/// <summary>Reads intent and care out of a commit message, falling back on the files touched when the message says little.</summary>
public static partial class CommitClassifier
{
    private static readonly HashSet<string> VagueWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "wip", "fix", "fixes", "fixed", "bug", "bugs", "bugfix", "update", "updates", "updated", "change", "changes", "changed", "stuff",
        "misc", "minor", "test", "testing", "asdf", "commit", "save", "done", "more", "cleanup", "tmp", "temp", "final", "new", "code",
        "work", "edit", "edits", "small", "tweak", "tweaks", "progress", "checkpoint", "it", "things", "something", "improvements", "ok", "x",
    };

    public static void Classify(CommitInfo c)
    {
        var subject = c.Subject.Trim();
        var lower = subject.ToLowerInvariant();

        var conv = Conventional().Match(subject);
        if (conv.Success)
        {
            c.Conventional = true;
            c.Type = conv.Groups[1].Value.ToLowerInvariant() switch
            {
                "feat" or "feature" => "feat",
                "fix" or "bugfix" or "hotfix" => "fix",
                "docs" or "doc" => "docs",
                "test" or "tests" => "test",
                "refactor" => "refactor",
                "perf" => "perf",
                "build" or "ci" => "build",
                "deps" => "deps",
                "style" => "style",
                "revert" => "revert",
                _ => "chore",
            };
            if (c.Type is "chore" or "build" && DepWords().IsMatch(lower)) c.Type = "deps";
        }
        else if (c.IsMerge || lower.StartsWith("merge ")) c.Type = "merge";
        else if (c.RevertsSha is not null || lower.StartsWith("revert")) c.Type = "revert";
        else if (DepWords().IsMatch(lower)) c.Type = "deps";
        else if (FixWords().IsMatch(lower)) c.Type = "fix";
        else if (TestWords().IsMatch(lower)) c.Type = "test";
        else if (DocWords().IsMatch(lower)) c.Type = "docs";
        else if (RefactorWords().IsMatch(lower)) c.Type = "refactor";
        else if (PerfWords().IsMatch(lower)) c.Type = "perf";
        else if (BuildWords().IsMatch(lower)) c.Type = "build";
        else if (StyleWords().IsMatch(lower)) c.Type = "style";
        else if (FeatWords().IsMatch(lower)) c.Type = "feat";
        else c.Type = FromFiles(c);
        if (c.IsMerge) c.Type = "merge";
        if (c.RevertsSha is not null) c.Type = "revert";

        var words = Word().Matches(lower).Select(m => m.Value).ToList();
        // "Update CHANGES" or "fix setup.py" names what it touched; "update" and "FIX" do not.
        var namesSomething = subject.Any(char.IsLower) && NamedThing().IsMatch(subject);
        c.Vague = !c.IsMerge && !namesSomething && (words.Count == 0 || words.Count <= 2 && words.All(VagueWords.Contains));

        if (c.IsMerge) { c.MessageScore = -1; return; }
        var score = 55;
        score += subject.Length switch { < 8 => -15, < 15 => -5, <= 72 => 15, <= 100 => 0, _ => -10 };
        if (c.Conventional || subject.Length > 0 && char.IsUpper(subject[0])) score += 10;
        if (c.BodyLength > 20) score += 10;
        else if (c.Lines <= 20) score += 5;
        if (c.HasIssueRef || c.HasPrRef) score += 10;
        if (c.Vague) score -= 30;
        if (subject.EndsWith('.')) score -= 5;
        if (lower.StartsWith("wip") || lower.Contains("[wip]")) score -= 10;
        c.MessageScore = Math.Clamp(score, 0, 100);
    }

    private static string FromFiles(CommitInfo c)
    {
        if (c.Files.Length == 0) return "other";
        if (c.Files.All(f => PathClassifier.IsDocs(f.Path))) return "docs";
        if (c.Files.All(f => PathClassifier.IsTest(f.Path))) return "test";
        if (c.Files.All(f => PathClassifier.IsDependencyFile(f.Path))) return "deps";
        if (c.Files.All(f => PathClassifier.CiSystem(f.Path) is not null)) return "build";
        return "other";
    }

    [GeneratedRegex(@"^(feat|feature|fix|bugfix|hotfix|docs?|tests?|refactor|perf|build|ci|deps|style|revert|chore|release|wip|improvement|security)(\([^)]{1,60}\))?!?:\s", RegexOptions.IgnoreCase)]
    private static partial Regex Conventional();
    [GeneratedRegex(@"\b[A-Z][A-Z0-9_]{3,}\b|[\w\-]+\.[A-Za-z]{1,5}\b|/\w")]
    private static partial Regex NamedThing();
    [GeneratedRegex(@"\b(fix|fixes|fixed|fixing|bug|bugs|bugfix|hotfix|patch|resolve[sd]?|crash|crashes|error|fault|defect|regression|broken|breaks?|npe|null ?ref|leak|deadlock|workaround|oops)\b")]
    private static partial Regex FixWords();
    [GeneratedRegex(@"\b(add|adds|added|adding|implement|implements|implemented|introduce|introduces|support|supports|feature|new|create|creates|created|enable|allow|allows)\b")]
    private static partial Regex FeatWords();
    [GeneratedRegex(@"\b(doc|docs|documentation|readme|changelog|comment|comments|typo|typos|javadoc|docstring|license|licence)\b")]
    private static partial Regex DocWords();
    [GeneratedRegex(@"\b(test|tests|testing|spec|specs|coverage|unittest|unit test|e2e|fixture|fixtures|mock|mocks)\b")]
    private static partial Regex TestWords();
    [GeneratedRegex(@"\b(refactor|refactors|refactored|refactoring|cleanup|clean up|cleaned|rename|renames|renamed|restructure|simplify|simplified|move|moved|reorganize|reorganise|extract|extracted|dedupe|deduplicate|tidy|remove unused|dead code)\b")]
    private static partial Regex RefactorWords();
    [GeneratedRegex(@"\b(perf|performance|optimi[sz]e[sd]?|optimi[sz]ation|speed ?up|faster|cache|caching|benchmark)\b")]
    private static partial Regex PerfWords();
    [GeneratedRegex(@"\b(ci|build|pipeline|workflow|docker|dockerfile|deploy|deployment|release|version|makefile|github actions|gitlab-ci|jenkins|publish|packaging)\b")]
    private static partial Regex BuildWords();
    [GeneratedRegex(@"\b(bump|bumps|bumped|upgrade|upgrades|upgraded|dependency|dependencies|deps|dependabot|renovate|update .+ to v?\d|pin |lockfile)\b")]
    private static partial Regex DepWords();
    [GeneratedRegex(@"\b(format|formatting|lint|linting|whitespace|prettier|style|indent|indentation|eslint|black|gofmt|rustfmt)\b")]
    private static partial Regex StyleWords();
    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex Word();
}
