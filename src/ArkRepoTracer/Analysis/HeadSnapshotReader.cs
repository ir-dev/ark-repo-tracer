using System.Buffers;
using System.Text;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Analysis;

/// <summary>
/// Pass three: the tree as it stands at HEAD. Counts lines per file, measures a language-agnostic complexity,
/// counts the debt and silenced warnings that are still there, checks which secrets from history are still live,
/// and weighs the biggest blobs the history carries.
/// </summary>
public sealed class HeadSnapshotReader
{
    private readonly GitRunner _git;

    public HeadSnapshotReader(GitRunner git) => _git = git;

    private const int MaxFilesToRead = 150_000;

    public async Task<HeadSnapshot> ReadAsync(string repo, IReadOnlyCollection<string> secretNeedles, int maxFileKb, Action<int, int> progress, CancellationToken ct)
    {
        var snapshot = new HeadSnapshot();
        var tree = await _git.RunAsync(repo, ["ls-tree", "-r", "-l", "-z", "HEAD"], timeout: TimeSpan.FromMinutes(5), ct: ct, maxOutputChars: 512 * 1024 * 1024);
        foreach (var entry in tree.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) continue;
            var meta = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (meta.Length < 4) continue;
            if (meta[1] == "commit") { snapshot.Submodules++; continue; }
            if (meta[1] != "blob") continue;
            _ = long.TryParse(meta[3], out var size);
            var path = entry[(tab + 1)..];
            var file = new HeadFile
            {
                Path = path, Sha = meta[2], Size = size, Mode = meta[0],
                Kind = PathClassifier.Kind(path), Language = PathClassifier.Language(path),
                Binary = PathClassifier.IsBinaryExtension(path),
            };
            snapshot.Files.Add(file);
            snapshot.ByPath[path] = file;
        }

        var readable = snapshot.Files.Where(f => !f.Binary && f.Size > 0 && f.Size <= maxFileKb * 1024L && f.Mode != "120000").ToList();
        if (readable.Count > MaxFilesToRead)
        {
            snapshot.LinesEstimated = true;
            foreach (var f in readable.Skip(MaxFilesToRead)) f.Lines = (int)Math.Min(int.MaxValue, f.Size / 32);
            readable = readable.Take(MaxFilesToRead).ToList();
        }
        await Task.Run(() => ReadBlobs(repo, snapshot, readable, secretNeedles, progress, ct), ct);
        await Task.Run(() => WeighBlobs(repo, snapshot, ct), ct);
        return snapshot;
    }

    private void ReadBlobs(string repo, HeadSnapshot snapshot, List<HeadFile> files, IReadOnlyCollection<string> needles, Action<int, int> progress, CancellationToken ct)
    {
        if (files.Count == 0) return;
        var needleList = needles.Where(n => n.Length >= 6).Distinct(StringComparer.Ordinal).ToArray();
        var anyNeedle = needleList.Length > 0 ? SearchValues.Create(needleList, StringComparison.Ordinal) : null;

        using var stream = _git.Stream(repo, ["cat-file", "--batch"], withStdin: true);
        var writer = Task.Run(() =>
        {
            try
            {
                foreach (var f in files) stream.Input.Write(f.Sha + "\n");
                stream.Input.Close();
            }
            catch (IOException) { }
        }, ct);

        using var raw = new BufferedStream(stream.RawOutput, 256 * 1024);
        var buffer = new byte[256 * 1024];
        var header = new byte[128];
        var done = 0;
        foreach (var file in files)
        {
            if (ct.IsCancellationRequested) { stream.Stop(); ct.ThrowIfCancellationRequested(); }
            var n = 0;
            int b;
            while ((b = raw.ReadByte()) >= 0 && b != '\n' && n < header.Length) header[n++] = (byte)b;
            if (b < 0) break;
            var parts = Encoding.ASCII.GetString(header, 0, n).Split(' ');
            if (parts.Length < 3 || !int.TryParse(parts[2], out var size)) continue;
            if (buffer.Length < size + 1) buffer = new byte[size + 1];
            raw.ReadExactly(buffer, 0, size + 1);

            var bytes = buffer.AsSpan(0, size);
            if (bytes[..Math.Min(size, 8000)].IndexOf((byte)0) >= 0) { file.Binary = true; continue; }
            Measure(file, Encoding.UTF8.GetString(bytes), snapshot, anyNeedle, needleList);
            if (++done % 500 == 0) progress(done, files.Count);
        }
        writer.Wait(ct);
        progress(files.Count, files.Count);
    }

    private static void Measure(HeadFile file, string text, HeadSnapshot snapshot, SearchValues<string>? anyNeedle, string[] needles)
    {
        var lines = 0;
        var complexity = 0;
        var conflictStart = false;
        var scanMarkers = file.Kind is not (FileKind.Generated or FileKind.Asset);
        var test = file.Kind == FileKind.Test;
        var docs = file.Kind == FileKind.Docs;

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            lines++;
            if (!scanMarkers || line.Length == 0) continue;

            var indent = 0;
            var i = 0;
            for (; i < line.Length; i++)
            {
                if (line[i] == ' ') indent++;
                else if (line[i] == '\t') indent += 4;
                else break;
            }
            if (i < line.Length) complexity += 1 + indent / 4;

            var flags = LineSignals.Classify(line, test, out var kind);
            if (flags == LineFlag.None) continue;
            if ((flags & LineFlag.Todo) != 0) file.Todo++;
            if ((flags & LineFlag.Fixme) != 0) file.Fixme++;
            if ((flags & LineFlag.Hack) != 0) file.Hack++;
            if ((flags & LineFlag.SkippedTest) != 0) file.SkippedTests++;
            if ((flags & LineFlag.Suppression) != 0)
            {
                file.Suppressions++;
                snapshot.SuppressionKinds[kind!] = snapshot.SuppressionKinds.GetValueOrDefault(kind!) + 1;
            }
            if (!docs)
            {
                if ((flags & LineFlag.ConflictStart) != 0) conflictStart = true;
                if ((flags & LineFlag.ConflictEnd) != 0 && conflictStart) file.ConflictMarkers++;
            }
        }
        if (text.Length > 0 && text[^1] == '\n') lines--;   // EnumerateLines yields a final empty line after a trailing newline
        file.Lines = Math.Max(lines, text.Length > 0 ? 1 : 0);
        file.Complexity = complexity;

        // The few files the recommendations read (README, CI and Docker files) are kept for the length of the trace.
        if (snapshot.KeyTexts.Count < RecommendationService.MaxKeyFiles && RecommendationService.ReadsFile(file.Path))
            snapshot.KeyTexts[file.Path] = text.Length > RecommendationService.MaxKeyFileChars ? text[..RecommendationService.MaxKeyFileChars] : text;

        if (file.Path.EndsWith(".gitattributes", StringComparison.Ordinal) && text.Contains("filter=lfs", StringComparison.Ordinal))
            snapshot.UsesLfs = true;

        if (anyNeedle is not null && text.AsSpan().ContainsAny(anyNeedle))
            foreach (var needle in needles)
                if (text.Contains(needle, StringComparison.Ordinal)) snapshot.LiveNeedles.Add(needle);
    }

    /// <summary>Finds the largest blobs anywhere in history and whether each is still part of HEAD.</summary>
    private void WeighBlobs(string repo, HeadSnapshot snapshot, CancellationToken ct)
    {
        const int Keep = 300; // versions, not files: one lockfile can fill a short list on its own
        var top = new PriorityQueue<string, long>();
        long total = 0;
        using (var stream = _git.Stream(repo, ["cat-file", "--batch-all-objects", "--unordered", "--batch-check=%(objecttype) %(objectsize) %(objectname)"]))
        {
            string? line;
            while ((line = stream.Output.ReadLine()) is not null)
            {
                if (ct.IsCancellationRequested) { stream.Stop(); ct.ThrowIfCancellationRequested(); }
                if (!line.StartsWith("blob ", StringComparison.Ordinal)) continue;
                var space = line.IndexOf(' ', 5);
                if (space < 0 || !long.TryParse(line.AsSpan(5, space - 5), out var size)) continue;
                total += size;
                if (size < 100 * 1024) continue;
                if (top.Count < Keep) top.Enqueue(line[(space + 1)..], size);
                else if (top.TryPeek(out _, out var smallest) && size > smallest)
                {
                    top.Dequeue();
                    top.Enqueue(line[(space + 1)..], size);
                }
            }
        }
        snapshot.HistoryBlobBytes = total;
        if (top.Count == 0) return;

        var wanted = new Dictionary<string, long>(StringComparer.Ordinal);
        while (top.TryDequeue(out var sha, out var size)) wanted[sha] = size;
        var headShas = snapshot.Files.ToLookup(f => f.Sha, f => f.Path);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sha in wanted.Keys)
            if (headShas[sha].FirstOrDefault() is { } atHead) names[sha] = atHead;

        if (names.Count < wanted.Count)
        {
            using var stream = _git.Stream(repo, ["rev-list", "--objects", "--all"]);
            string? line;
            while ((line = stream.Output.ReadLine()) is not null)
            {
                if (ct.IsCancellationRequested) { stream.Stop(); ct.ThrowIfCancellationRequested(); }
                if (line.Length < 42) continue;
                var sha = line[..40];
                if (!wanted.ContainsKey(sha) || names.ContainsKey(sha)) continue;
                names[sha] = line[41..];
                if (names.Count == wanted.Count) { stream.Stop(); break; }
            }
        }
        foreach (var (sha, size) in wanted.OrderByDescending(kv => kv.Value))
            snapshot.BiggestBlobs.Add((names.GetValueOrDefault(sha, "(unreachable object)"), size, headShas.Contains(sha)));
    }
}
