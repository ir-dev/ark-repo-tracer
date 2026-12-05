using System.Diagnostics;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Analysis;

/// <summary>
/// Pass two: every line any commit ever added or removed. This is where secrets that were "deleted" long ago are
/// still found, and where debt markers, silenced warnings, skipped tests and committed merge conflicts are dated.
/// </summary>
public sealed class PatchScanner
{
    private readonly GitRunner _git;

    public PatchScanner(GitRunner git) => _git = git;

    private const int MaxUniqueSecrets = 400;
    private const int MaxPerRuleAndFile = 5;

    public Task<PatchFindings> ScanAsync(string repo, int totalCommits, TimeSpan budget, Action<int, int> progress, CancellationToken ct) =>
        Task.Run(() => Scan(repo, totalCommits, budget, progress, ct), ct);

    private PatchFindings Scan(string repo, int totalCommits, TimeSpan budget, Action<int, int> progress, CancellationToken ct)
    {
        var findings = new PatchFindings();
        var secrets = new Dictionary<(string Rule, string Value), RawSecret>();
        var perFile = new Dictionary<(string Rule, string File), int>();
        var clock = Stopwatch.StartNew();

        using var stream = _git.Stream(repo,
            ["log", "--all", "--reverse", "--date-order", "-p", "--unified=0", "-M", "--no-color", "--no-ext-diff", "--no-textconv", "--format=%x01%H"]);

        string sha = "";
        CommitSignals? signals = null;
        string? path = null;
        bool inHunks = false, testPath = false, scanMarkers = false, scanSecrets = false, conflictStart = false, markdownLike = false;
        var newLine = 0;
        long lineCount = 0;
        var stop = false;

        CommitSignals Signals() => signals ??= findings.PerCommit[sha] = new CommitSignals();

        void OnSecret(SecretRule rule, string value)
        {
            var key = (rule.Id, value);
            if (secrets.TryGetValue(key, out var seen)) { seen.Occurrences++; return; }
            var fileKey = (rule.Id, path!);
            var n = perFile.GetValueOrDefault(fileKey);
            if (secrets.Count >= MaxUniqueSecrets || n >= MaxPerRuleAndFile) { findings.SecretsSuppressed++; return; }
            perFile[fileKey] = n + 1;
            secrets[key] = new RawSecret { Rule = rule, Value = value, Sha = sha, File = path!, Line = newLine };
        }

        BoundedLines.Read(stream.Output, SecretScanner.MaxLineLength + 8, line =>
        {
            if (stop || line.Length == 0) return;
            switch (line[0])
            {
                case '\x01':
                    if (line.Length >= 41)
                    {
                        sha = line.Slice(1, 40).ToString();
                        signals = null;
                        path = null;
                        inHunks = false;
                        findings.CommitsScanned++;
                        if (findings.CommitsScanned % 250 == 0)
                        {
                            progress(findings.CommitsScanned, totalCommits);
                            if (ct.IsCancellationRequested || clock.Elapsed > budget) stop = true;
                        }
                    }
                    return;
                case 'd' when line.StartsWith("diff --git ", StringComparison.Ordinal):
                    path = null;
                    inHunks = false;
                    conflictStart = false;
                    return;
                case '+' when !inHunks && line.StartsWith("+++ ", StringComparison.Ordinal):
                {
                    var p = line[4..];
                    if (p.StartsWith("b/", StringComparison.Ordinal)) path = p[2..].ToString();
                    else path = null;   // /dev/null: the file was deleted
                    if (path is not null)
                    {
                        var generated = PathClassifier.IsGenerated(path);
                        testPath = PathClassifier.IsTest(path);
                        scanMarkers = !generated && !PathClassifier.IsBinaryExtension(path);
                        scanSecrets = !PathClassifier.IsLockfile(path) && !path.EndsWith(".map", StringComparison.Ordinal) &&
                                      !path.EndsWith(".min.js", StringComparison.Ordinal) && !path.EndsWith(".sum", StringComparison.Ordinal) &&
                                      !path.EndsWith(".snap", StringComparison.Ordinal) && !PathClassifier.IsBinaryExtension(path);
                        markdownLike = PathClassifier.IsDocs(path) || path.EndsWith(".patch", StringComparison.Ordinal) || path.EndsWith(".diff", StringComparison.Ordinal);
                    }
                    return;
                }
                case '@' when line.StartsWith("@@ ", StringComparison.Ordinal):
                {
                    inHunks = true;
                    var plus = line.IndexOf('+');
                    newLine = 0;
                    if (plus > 0)
                    {
                        var rest = line[(plus + 1)..];
                        var end = rest.IndexOfAny(',', ' ');
                        _ = int.TryParse(end < 0 ? rest : rest[..end], out newLine);
                    }
                    return;
                }
                case '+' when inHunks && path is not null:
                {
                    var content = line[1..];
                    lineCount++;
                    if (scanMarkers)
                    {
                        var flags = LineSignals.Classify(content, testPath, out _);
                        if (flags != LineFlag.None)
                        {
                            var s = Signals();
                            if ((flags & (LineFlag.Todo | LineFlag.Fixme | LineFlag.Hack)) != 0) s.DebtAdded++;
                            if ((flags & LineFlag.Suppression) != 0) s.SuppressionsAdded++;
                            if ((flags & LineFlag.SkippedTest) != 0) s.SkipsAdded++;
                            if (!markdownLike)
                            {
                                if ((flags & LineFlag.ConflictStart) != 0) conflictStart = true;
                                if ((flags & LineFlag.ConflictEnd) != 0 && conflictStart) s.ConflictMarkers = true;
                            }
                        }
                    }
                    if (scanSecrets) SecretScanner.Scan(content, OnSecret);
                    newLine++;
                    return;
                }
                case '-' when inHunks && path is not null && scanMarkers:
                {
                    var flags = LineSignals.Classify(line[1..], testPath, out _);
                    if ((flags & (LineFlag.Todo | LineFlag.Fixme | LineFlag.Hack)) != 0) Signals().DebtRemoved++;
                    return;
                }
            }
        }, () => stop);

        if (stop)
        {
            stream.Stop();
            ct.ThrowIfCancellationRequested();
            findings.Partial = true;
        }
        findings.LinesScanned = lineCount;
        findings.Secrets.AddRange(secrets.Values);
        progress(findings.CommitsScanned, Math.Max(totalCommits, findings.CommitsScanned));
        return findings;
    }
}

/// <summary>Reads lines without ever holding more than a bounded prefix of one (history contains megabyte-long lines).</summary>
public static class BoundedLines
{
    public delegate void LineHandler(ReadOnlySpan<char> line);

    public static void Read(TextReader reader, int maxLine, LineHandler onLine, Func<bool> shouldStop)
    {
        var buffer = new char[128 * 1024];
        var line = new char[maxLine];
        var length = 0;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            var span = buffer.AsSpan(0, read);
            while (span.Length > 0)
            {
                var nl = span.IndexOf('\n');
                var chunk = nl < 0 ? span : span[..nl];
                var take = Math.Min(chunk.Length, maxLine - length);
                if (take > 0)
                {
                    chunk[..take].CopyTo(line.AsSpan(length));
                    length += take;
                }
                if (nl < 0) break;
                var end = length > 0 && line[length - 1] == '\r' ? length - 1 : length;
                onLine(line.AsSpan(0, end));
                length = 0;
                span = span[(nl + 1)..];
            }
            if (shouldStop()) return;
        }
        if (length > 0) onLine(line.AsSpan(0, length));
    }
}
