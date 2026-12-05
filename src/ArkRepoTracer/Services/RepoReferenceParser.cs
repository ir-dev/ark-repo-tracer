using System.Text.RegularExpressions;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

/// <summary>
/// Turns whatever was pasted into the box into a <see cref="RepoRef"/>: browser URLs (with /tree, /blob, /pull …),
/// clone URLs (https, ssh, scp-style, git://), <c>owner/repo</c> shorthand, <c>git clone …</c> and
/// <c>gh repo clone …</c> command lines, npm-style <c>github:owner/repo</c>, markdown links and GitHub numeric ids.
/// Pure and offline: it never touches the network.
/// </summary>
public sealed partial class RepoReferenceParser
{
    private readonly bool _allowLocal;

    public RepoReferenceParser(bool allowLocal = false) => _allowLocal = allowLocal;

    private static readonly HashSet<string> CommandWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "git", "clone", "gh", "repo", "view", "remote", "add", "set-url", "origin", "upstream", "fetch", "pull",
        "submodule", "npx", "degit", "glab", "sudo", "$", ">", "hub", "fork", "browse",
    };

    // git clone flags that take a value in the next token.
    private static readonly HashSet<string> ValueFlags = new(StringComparer.Ordinal)
    {
        "-b", "--branch", "-o", "--origin", "-c", "--config", "--depth", "--reference", "--filter", "-j", "--jobs",
        "--shallow-since", "--shallow-exclude", "--template", "--separate-git-dir", "-u", "--upload-pack",
        "--recurse-submodules", "--revision", "--bundle-uri",
    };

    public ParseOutcome Parse(string? raw)
    {
        var notes = new List<string>();
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return Fail("Paste a repository link, a clone command or owner/repo.");
        if (text.Length > 2000) return Fail("That is too long to be a repository reference.");

        // [label](url) and <url>
        var md = MarkdownLink().Match(text);
        if (md.Success) { text = md.Groups[1].Value; notes.Add("Took the link out of the markdown."); }
        text = text.Trim().Trim('<', '>', '"', '\'', '`', ',', ';').Trim();

        string? branch = null;
        var token = text;
        if (text.Any(char.IsWhiteSpace))
        {
            token = PickToken(text, ref branch) ?? "";
            if (token.Length == 0) return Fail("Could not find a repository reference in that text.");
            notes.Add("Read the repository out of the command line.");
        }
        token = token.Trim('<', '>', '"', '\'', '`', ',', ';');

        try
        {
            var outcome = ParseToken(token, branch, notes);
            return outcome;
        }
        catch (FormatException ex)
        {
            return Fail(ex.Message);
        }

        ParseOutcome Fail(string message) => new() { Error = message, Notes = notes };
    }

    private static string? PickToken(string text, ref string? branch)
    {
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? found = null;
        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i].Trim('"', '\'', '`');
            if (t == "--") break;
            if (t.StartsWith('-'))
            {
                if (t is "-b" or "--branch" && i + 1 < tokens.Length) branch = tokens[i + 1].Trim('"', '\'');
                else if (t.StartsWith("--branch=", StringComparison.Ordinal)) branch = t["--branch=".Length..];
                if (ValueFlags.Contains(t)) i++;
                continue;
            }
            if (CommandWords.Contains(t)) continue;
            if (found is null && LooksLikeReference(t)) found = t;
        }
        return found;
    }

    private static bool LooksLikeReference(string t) =>
        t.Contains('/') || t.Contains(':') || NumericId().IsMatch(t);

    private ParseOutcome ParseToken(string token, string? branch, List<string> notes)
    {
        // 1. GitHub numeric repository id
        var idMatch = NumericId().Match(token);
        if (idMatch.Success && long.TryParse(idMatch.Groups[1].Value, out var id) && id > 0)
        {
            notes.Add("A bare number is read as a GitHub repository id.");
            return Ok(new RepoRef
            {
                Provider = RepoProvider.GitHub, Host = "github.com", Path = "", NumericId = id,
                CloneUrl = "", WebUrl = $"https://api.github.com/repositories/{id}", Branch = branch,
            });
        }

        // 2. npm-style shorthands: github:owner/repo, gh:owner/repo, gitlab:group/repo, bitbucket:owner/repo
        var pre = PrefixShorthand().Match(token);
        if (pre.Success)
        {
            var host = pre.Groups[1].Value.ToLowerInvariant() switch
            {
                "github" or "gh" => "github.com",
                "gitlab" or "gl" => "gitlab.com",
                _ => "bitbucket.org",
            };
            return FromHostPath(host, pre.Groups[2].Value, branch, null, notes);
        }

        // 3. Local paths and file:// (only when the host explicitly allows it)
        if (token.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || token.StartsWith('/') ||
            token.StartsWith("./", StringComparison.Ordinal) || token.StartsWith("~/", StringComparison.Ordinal) ||
            WindowsPath().IsMatch(token))
        {
            if (!_allowLocal) throw new FormatException("Local paths are not accepted. Paste a link to a hosted repository.");
            var path = token.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(token).LocalPath : token;
            path = System.IO.Path.GetFullPath(path);
            return Ok(new RepoRef
            {
                Provider = RepoProvider.Local, Host = "localhost",
                Path = System.IO.Path.GetFileName(path.TrimEnd('/', '\\')),
                CloneUrl = new Uri(path).AbsoluteUri, WebUrl = "", Branch = branch,
            });
        }

        // 4. URLs with a scheme
        var scheme = Scheme().Match(token);
        if (scheme.Success)
        {
            var s = scheme.Groups[1].Value.ToLowerInvariant();
            if (s.StartsWith("git+", StringComparison.Ordinal)) { s = s[4..]; token = token[4..]; }
            if (s is not ("http" or "https" or "ssh" or "git"))
                throw new FormatException($"“{s}://” links are not supported. Use the repository's https link.");
            if (!Uri.TryCreate(token, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                throw new FormatException("That link is not a valid URL.");

            RepoCredential? embedded = null;
            if (s is "http" or "https" && uri.UserInfo.Length > 0)
            {
                var parts = uri.UserInfo.Split(':', 2);
                var user = Uri.UnescapeDataString(parts[0]);
                var pass = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
                var azureOrgPrefix = uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase) && pass.Length == 0;
                if (pass.Length > 0) embedded = new RepoCredential(user, pass);
                else if (!azureOrgPrefix && user.Length >= 20 && !user.Equals("git", StringComparison.OrdinalIgnoreCase))
                    embedded = new RepoCredential(null, user);
                if (embedded is not null)
                    notes.Add("The link carried a credential. It was taken out of the address and will only be used, in memory, for this trace.");
            }
            if (s is "ssh" or "git") notes.Add("Converted to the https address of the same repository.");
            if (s == "http") notes.Add("Upgraded http to https.");

            var hostPort = uri.Host.ToLowerInvariant();
            if (s is "http" or "https" && !uri.IsDefaultPort && !(s == "http" && uri.Port == 80)) hostPort += ":" + uri.Port;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            return FromHostPath(hostPort, path, branch, embedded, notes);
        }

        // 5. scp-style: git@host:owner/repo.git
        var scp = ScpLike().Match(token);
        if (scp.Success)
        {
            notes.Add("Converted the SSH address to the https address of the same repository.");
            return FromHostPath(scp.Groups[1].Value.ToLowerInvariant(), scp.Groups[2].Value, branch, null, notes);
        }

        // 6. host/path without a scheme: github.com/owner/repo
        var bare = BareHost().Match(token);
        if (bare.Success)
            return FromHostPath(bare.Groups[1].Value.ToLowerInvariant(), bare.Groups[2].Value, branch, null, notes);

        // 7. owner/repo, owner/repo@branch, owner/repo#branch
        var shorthand = Shorthand().Match(token);
        if (shorthand.Success)
        {
            if (shorthand.Groups[3].Success) branch ??= shorthand.Groups[3].Value;
            notes.Add("owner/repo is read as a GitHub repository.");
            return FromHostPath("github.com", shorthand.Groups[1].Value + "/" + shorthand.Groups[2].Value, branch, null, notes);
        }

        throw new FormatException("That does not look like a repository. Try a link, owner/repo, or a clone command.");

        ParseOutcome Ok(RepoRef repo) => new() { Repo = repo, Notes = notes };
    }

    private static ParseOutcome FromHostPath(string host, string rawPath, string? branch, RepoCredential? credential, List<string> notes)
    {
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        var path = rawPath.Split('?', '#')[0];
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segs.Any(s => s is "." or ".." || s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
            throw new FormatException("That repository path contains characters a repository cannot have.");
        if (!HostName().IsMatch(host)) throw new FormatException("That host name is not valid.");

        RepoRef repo = host switch
        {
            "github.com" or "github.dev" or "github1s.com" => GitHub(segs, ref branch),
            "raw.githubusercontent.com" => GitHubRaw(segs, ref branch),
            "api.github.com" => GitHubApi(segs),
            "vscode.dev" when segs.Count >= 3 && segs[0] == "github" => GitHub(segs.Skip(1).ToList(), ref branch),
            "gist.github.com" => Gist(segs),
            "bitbucket.org" => Bitbucket(segs, ref branch),
            "dev.azure.com" or "ssh.dev.azure.com" => AzureDevOps(segs, ref branch),
            _ when host.EndsWith(".visualstudio.com", StringComparison.Ordinal) => VisualStudio(host, segs, ref branch),
            _ when host == "gitlab.com" || host.StartsWith("gitlab.", StringComparison.Ordinal) => GitLab(host, segs, ref branch),
            _ => Generic(host, segs, ref branch),
        };
        return new ParseOutcome { Repo = repo with { Branch = branch }, EmbeddedCredential = credential, Notes = notes };
    }

    private static string StripGit(string name) =>
        name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static RepoRef GitHub(List<string> segs, ref string? branch)
    {
        if (segs.Count == 0) throw new FormatException("That is GitHub's home page. Add the owner and repository.");
        if (segs.Count == 1) throw new FormatException($"“{segs[0]}” is a GitHub user or organisation. Add the repository name: {segs[0]}/repo.");
        var owner = segs[0];
        var name = StripGit(segs[1]);
        if (!GitHubOwner().IsMatch(owner) || !GitHubRepo().IsMatch(name))
            throw new FormatException("That is not a valid GitHub owner/repository name.");
        if (segs.Count >= 4 && segs[2] is "tree" or "blob" or "commits" or "blame" or "raw") branch ??= segs[3];
        return new RepoRef
        {
            Provider = RepoProvider.GitHub, Host = "github.com", Path = $"{owner}/{name}",
            CloneUrl = $"https://github.com/{owner}/{name}.git", WebUrl = $"https://github.com/{owner}/{name}",
        };
    }

    private static RepoRef GitHubRaw(List<string> segs, ref string? branch)
    {
        if (segs.Count < 2) throw new FormatException("That raw link does not name a repository.");
        if (segs.Count >= 3) branch ??= segs[2];
        return GitHub(segs.Take(2).ToList(), ref branch);
    }

    private static RepoRef GitHubApi(List<string> segs)
    {
        string? none = null;
        if (segs.Count >= 3 && segs[0] == "repos") return GitHub(segs.Skip(1).Take(2).ToList(), ref none);
        if (segs.Count >= 2 && segs[0] == "repositories" && long.TryParse(segs[1], out var id))
            return new RepoRef
            {
                Provider = RepoProvider.GitHub, Host = "github.com", Path = "", NumericId = id, CloneUrl = "",
                WebUrl = $"https://api.github.com/repositories/{id}",
            };
        throw new FormatException("That GitHub API link does not point at a repository.");
    }

    private static RepoRef Gist(List<string> segs)
    {
        var id = StripGit(segs.LastOrDefault() ?? "");
        if (!GistId().IsMatch(id)) throw new FormatException("That gist link does not carry a gist id.");
        return new RepoRef
        {
            Provider = RepoProvider.Gist, Host = "gist.github.com", Path = id,
            CloneUrl = $"https://gist.github.com/{id}.git", WebUrl = $"https://gist.github.com/{id}",
        };
    }

    private static RepoRef GitLab(string host, List<string> segs, ref string? branch)
    {
        var dash = segs.IndexOf("-");
        if (dash >= 0)
        {
            if (segs.Count > dash + 2 && segs[dash + 1] is "tree" or "blob" or "commits") branch ??= segs[dash + 2];
            segs = segs.Take(dash).ToList();
        }
        if (segs.Count < 2) throw new FormatException("A GitLab project needs a group and a project name: group/project.");
        segs[^1] = StripGit(segs[^1]);
        var path = string.Join('/', segs);
        return new RepoRef
        {
            Provider = RepoProvider.GitLab, Host = host, Path = path,
            CloneUrl = $"https://{host}/{path}.git", WebUrl = $"https://{host}/{path}",
        };
    }

    private static RepoRef Bitbucket(List<string> segs, ref string? branch)
    {
        if (segs.Count < 2) throw new FormatException("A Bitbucket repository needs a workspace and a name: workspace/repo.");
        var name = StripGit(segs[1]);
        if (segs.Count >= 4 && segs[2] is "src" or "branch" or "commits") branch ??= segs[3];
        return new RepoRef
        {
            Provider = RepoProvider.Bitbucket, Host = "bitbucket.org", Path = $"{segs[0]}/{name}",
            CloneUrl = $"https://bitbucket.org/{segs[0]}/{name}.git", WebUrl = $"https://bitbucket.org/{segs[0]}/{name}",
        };
    }

    private static RepoRef AzureDevOps(List<string> segs, ref string? branch)
    {
        // ssh form: v3/org/project/repo   https form: org/project/_git/repo   or just org/project
        string org, project, repo;
        if (segs.Count >= 4 && segs[0] == "v3") (org, project, repo) = (segs[1], segs[2], segs[3]);
        else
        {
            var git = segs.IndexOf("_git");
            if (git >= 2 && segs.Count > git + 1) (org, project, repo) = (segs[0], segs[git - 1], segs[git + 1]);
            else if (git == 1 && segs.Count > 2) (org, project, repo) = (segs[0], segs[2], segs[2]);
            else if (git < 0 && segs.Count == 2) (org, project, repo) = (segs[0], segs[1], segs[1]);
            else throw new FormatException("An Azure DevOps link looks like dev.azure.com/org/project/_git/repo.");
        }
        repo = StripGit(repo);
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_git/{Uri.EscapeDataString(repo)}";
        return new RepoRef
        {
            Provider = RepoProvider.AzureDevOps, Host = "dev.azure.com", Path = $"{org}/{project}/{repo}",
            CloneUrl = url, WebUrl = url,
        };
    }

    private static RepoRef VisualStudio(string host, List<string> segs, ref string? branch)
    {
        var git = segs.IndexOf("_git");
        if (git < 0 || segs.Count <= git + 1)
            throw new FormatException("A visualstudio.com link looks like org.visualstudio.com/project/_git/repo.");
        var kept = segs.Take(git + 2).Select(Uri.EscapeDataString);
        var url = $"https://{host}/{string.Join('/', kept)}";
        var org = host.Split('.')[0];
        var project = git >= 1 ? segs[git - 1] : segs[git + 1];
        return new RepoRef
        {
            Provider = RepoProvider.AzureDevOps, Host = host, Path = $"{org}/{project}/{segs[git + 1]}",
            CloneUrl = url, WebUrl = url,
        };
    }

    private static RepoRef Generic(string host, List<string> segs, ref string? branch)
    {
        // Cut the web-UI tail other forges add (Gitea/Forgejo/Codeberg: /src/branch/x, cgit: /tree/…).
        for (var i = 1; i < segs.Count; i++)
        {
            if (segs[i] is "-" or "src" or "tree" or "blob" or "commits" or "commit" or "pulls" or "issues" or "releases")
            {
                if (segs[i] == "src" && segs.Count > i + 2 && segs[i + 1] == "branch") branch ??= segs[i + 2];
                segs = segs.Take(i).ToList();
                break;
            }
        }
        if (segs.Count == 0) throw new FormatException($"“{host}” is a host, not a repository. Add the repository path.");
        var endsGit = segs[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase);
        var path = string.Join('/', segs);
        var web = $"https://{host}/{(endsGit ? path[..^4] : path)}";
        return new RepoRef
        {
            Provider = RepoProvider.Generic, Host = host, Path = endsGit ? path[..^4] : path,
            CloneUrl = $"https://{host}/{path}", WebUrl = web,
        };
    }

    [GeneratedRegex(@"\[[^\]]*\]\(([^)\s]+)\)")] private static partial Regex MarkdownLink();
    [GeneratedRegex(@"^(?:id:|#)?(\d{1,18})$", RegexOptions.IgnoreCase)] private static partial Regex NumericId();
    [GeneratedRegex(@"^(github|gh|gitlab|gl|bitbucket|bb):(?!//)([\w.\-/]+)$", RegexOptions.IgnoreCase)] private static partial Regex PrefixShorthand();
    [GeneratedRegex(@"^([a-z][a-z0-9+.\-]*)://", RegexOptions.IgnoreCase)] private static partial Regex Scheme();
    [GeneratedRegex(@"^(?:[\w.\-]+@)?([A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+):(?!//)(.+)$")] private static partial Regex ScpLike();
    [GeneratedRegex(@"^([A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+(?::\d+)?)/(.+)$")] private static partial Regex BareHost();
    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9\-]{0,38})/([\w.\-]{1,100}?)(?:\.git)?(?:[@#]([\w.\-/]+))?$")] private static partial Regex Shorthand();
    [GeneratedRegex(@"^[A-Za-z]:[\\/]")] private static partial Regex WindowsPath();
    [GeneratedRegex(@"^[a-z0-9]([a-z0-9\-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9\-]*[a-z0-9])?)*(:\d{1,5})?$")] private static partial Regex HostName();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9\-]{0,38}$")] private static partial Regex GitHubOwner();
    [GeneratedRegex(@"^[\w.\-]{1,100}$")] private static partial Regex GitHubRepo();
    [GeneratedRegex(@"^[0-9a-f]{7,40}$", RegexOptions.IgnoreCase)] private static partial Regex GistId();
}
