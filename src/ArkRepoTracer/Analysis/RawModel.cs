namespace ArkRepoTracer.Analysis;

/// <summary>One person (or bot) after their names and e-mail addresses have been folded together.</summary>
public sealed class Identity
{
    public int Id { get; init; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public bool IsBot { get; set; }
    public HashSet<string> Emails { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public readonly record struct FileChange(string Path, int Added, int Deleted, bool Binary, string? OldPath);

public sealed class CommitInfo
{
    public string Sha = "";
    public string[] Parents = [];
    public string AuthorName = "";
    public string AuthorEmail = "";
    public DateTimeOffset AuthorDate;
    public string CommitterName = "";
    public string CommitterEmail = "";
    public DateTimeOffset CommitDate;
    public string Subject = "";
    public int BodyLength;
    public string[] CoAuthors = [];
    /// <summary>The AI agent this commit declares, and the rule that said so. Null when nothing declares one.</summary>
    public Services.AiAttribution? Ai;
    public string? RevertsSha;
    public bool HasIssueRef;
    public bool HasPrRef;
    public FileChange[] Files = [];
    public long Added;
    public long Deleted;

    // Filled in after the walk.
    public Identity Who = null!;
    public string Type = "other";
    public bool Conventional;
    public int MessageScore;
    public bool Vague;
    public char Signature = 'N';       // N none, G gpg, S ssh, X x509
    public bool OnDefault;

    public bool IsMerge => Parents.Length > 1;
    public long Lines => Added + Deleted;
    public string Short => Sha.Length >= 8 ? Sha[..8] : Sha;
}

public sealed record BranchRef(string Name, string Sha, DateTimeOffset Date, string Author, bool Merged);
public sealed record TagRef(string Name, DateTimeOffset Date, string CommitSha);

public sealed class RepoHistory
{
    public List<CommitInfo> Commits { get; } = [];
    public Dictionary<string, CommitInfo> BySha { get; } = new(StringComparer.Ordinal);
    public List<BranchRef> Branches { get; } = [];
    public List<TagRef> Tags { get; } = [];
    public string DefaultBranch { get; set; } = "";
    public string HeadSha { get; set; } = "";
    public long PackSizeKb { get; set; }
    public List<Identity> People { get; } = [];
    public int MergedIdentities { get; set; }
}

/// <summary>A file as it stands at HEAD.</summary>
public sealed class HeadFile
{
    public string Path = "";
    public string Sha = "";
    public long Size;
    public string Mode = "";
    public int Lines = -1;             // -1 = not counted (binary or too large)
    public bool Binary;
    public int Todo, Fixme, Hack;
    public int Suppressions;
    public int SkippedTests;
    public int ConflictMarkers;
    public int Complexity;             // indentation-weighted size, a language-agnostic stand-in for complexity
    public FileKind Kind;
    public string? Language;
}

public sealed class HeadSnapshot
{
    public List<HeadFile> Files { get; } = [];
    public Dictionary<string, HeadFile> ByPath { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> SuppressionKinds { get; } = new(StringComparer.Ordinal);
    public bool LinesEstimated { get; set; }
    public int Submodules { get; set; }
    public bool UsesLfs { get; set; }
    /// <summary>Secrets (by needle) still present in a file at HEAD.</summary>
    public HashSet<string> LiveNeedles { get; } = new(StringComparer.Ordinal);
    /// <summary>The text of the few files the recommendations read (README, CI and Docker files). Memory only; never stored.</summary>
    public Dictionary<string, string> KeyTexts { get; } = new(StringComparer.Ordinal);
    public List<(string Path, long Size, bool AtHead)> BiggestBlobs { get; } = [];
    public long HistoryBlobBytes { get; set; }
}

/// <summary>What the pass over every diff in history found.</summary>
public sealed class PatchFindings
{
    public List<RawSecret> Secrets { get; } = [];
    public int SecretsSuppressed { get; set; }
    public Dictionary<string, CommitSignals> PerCommit { get; } = new(StringComparer.Ordinal);
    public int CommitsScanned { get; set; }
    public long LinesScanned { get; set; }
    public bool Partial { get; set; }
}

public sealed class CommitSignals
{
    public int DebtAdded, DebtRemoved, SuppressionsAdded, SkipsAdded;
    public bool ConflictMarkers;
}

/// <summary>A secret as found. <see cref="Value"/> exists only in memory during a trace and is never written anywhere.</summary>
public sealed class RawSecret
{
    public required SecretRule Rule { get; init; }
    public required string Value { get; init; }
    public required string Sha { get; init; }
    public required string File { get; init; }
    public int Line { get; init; }
    public int Occurrences { get; set; } = 1;
}
