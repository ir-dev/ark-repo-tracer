using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace ArkRepoTracer.Services;

/// <summary>One command of a resolution, as the page shows it: filled in for this look where that was safe.</summary>
/// <param name="Code">The command. A placeholder whose value did not pass its pattern is left as it is, for the reader to fill in.</param>
/// <param name="Destructive">It deletes or rewrites something that may not come back. Shown after its dry run, with its caveats.</param>
/// <param name="Unfilled">The placeholders left in the code, with what each stands for.</param>
/// <param name="Caveats">For a destructive command: the resolution's DESTRUCTIVE caveats (restore windows, the public-package rule, multi-platform images).</param>
public sealed record FilledCommand(string Label, string Shell, string Code, bool Destructive, bool DryRun,
    IReadOnlyList<(string Placeholder, string Means)> Unfilled, IReadOnlyList<string> Caveats);

/// <summary>What a look knows that a command may carry. Every value is checked against a strict pattern before it is used.</summary>
public sealed record CommandValues(string? Owner, bool OwnerIsOrg, string? Repo, string? Package = null, string? PackageType = null, string? VersionId = null);

/// <summary>
/// Fills the lexicon's commands in for one account. A value goes in only when it passes a strict pattern for what it
/// is (a GitHub login, a repository name, a package name of its registry, a numeric version id), so nothing that could
/// break out of the quotes a command puts it in, or run as a command of its own, ever reaches the page. A value that
/// fails is not substituted: the placeholder stays, marked "fill in". No credential is ever among the values, and a
/// filled command that looks like one is not shown filled. The app runs none of these commands.
/// </summary>
public static partial class UsageCommands
{
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$")] private static partial Regex Login();
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")] private static partial Regex RepoName();
    [GeneratedRegex(@"^[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*$")] private static partial Regex ContainerName();
    [GeneratedRegex(@"^(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*$")] private static partial Regex NpmName();
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]*$")] private static partial Regex DottedName();
    [GeneratedRegex(@"^[1-9][0-9]{0,18}$")] private static partial Regex VersionId();
    [GeneratedRegex(@"gh[pousr]_|github_pat_", RegexOptions.IgnoreCase)] private static partial Regex TokenPrefix();
    [GeneratedRegex(@"gh[pousr]_[A-Za-z0-9]{10,}|github_pat_")] private static partial Regex TokenLike();
    [GeneratedRegex(@"ghcr\.io/[^\s:'""@)$]*$")] private static partial Regex InRegistryPath();

    public static bool IsLogin(string? value) => value is not null && Login().IsMatch(value) && !TokenPrefix().IsMatch(value);

    public static bool IsRepo(string? value) =>
        value is not null && value.Split('/') is [var owner, var name] && IsLogin(owner) && RepoName().IsMatch(name) && name is not ("." or "..") &&
        !TokenPrefix().IsMatch(value);

    public static bool IsPackageType(string? value) => value is not null && UsageLexicon.PackageTypes.Contains(value);

    /// <summary>A package name as its registry allows it, and nothing a shell would read as more than a word.</summary>
    public static bool IsPackageName(string? type, string? name) =>
        name is { Length: > 0 and <= 255 } && IsPackageType(type) && !TokenPrefix().IsMatch(name) && type switch
        {
            "container" or "docker" => ContainerName().IsMatch(name),
            "npm" => name.Length <= 214 && NpmName().IsMatch(name),
            "nuget" or "rubygems" => name.Length <= 100 && DottedName().IsMatch(name),
            "maven" => DottedName().IsMatch(name),
            _ => false,
        };

    public static bool IsVersionId(string? value) => value is not null && VersionId().IsMatch(value);

    /// <summary>The placeholders this look can fill, by their lexicon spelling ("{owner}"), each value checked.</summary>
    public static IReadOnlyDictionary<string, string> Values(CommandValues v)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (IsLogin(v.Owner))
        {
            values["{owner}"] = v.Owner!;
            values["{owner_api}"] = (v.OwnerIsOrg ? "orgs/" : "users/") + v.Owner;
        }
        if (IsRepo(v.Repo)) values["{repo}"] = v.Repo!;
        // A package goes in with its type, or not at all: a type alone would point a command at the wrong package.
        if (IsPackageName(v.PackageType, v.Package))
        {
            values["{package}"] = v.Package!;
            values["{package_api}"] = Uri.EscapeDataString(v.Package!);
            values["{package_type}"] = v.PackageType!;
        }
        if (IsVersionId(v.VersionId)) values["{version_id}"] = v.VersionId!;
        return values;
    }

    public static bool IsDestructive(LexiconCommand c) =>
        c.Label.StartsWith("DESTRUCTIVE", StringComparison.Ordinal) || UsageLexicon.DestructiveCode(c.Code);

    private static bool IsUndo(LexiconCommand c) =>
        c.Label.StartsWith("Undo", StringComparison.OrdinalIgnoreCase) || c.Label.Contains("restore", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A resolution's commands, filled in, in the order they are safe to read: the read-only steps and dry runs first,
    /// then what deletes, then how to undo it.
    /// </summary>
    /// <param name="destructiveValues">What a command that deletes may carry, when it is less than <paramref name="values"/>:
    /// its target goes in only when the resolution's own rule chose it, so a delete is never filled in with a package
    /// picked for a read-only step. Null: the same values as the rest.</param>
    public static IReadOnlyList<FilledCommand> For(LexiconResolution resolution, IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, string> placeholders,
        IReadOnlyDictionary<string, string>? destructiveValues = null)
    {
        var caveats = resolution.Caveats.Where(c => c.Contains("DESTRUCTIVE", StringComparison.Ordinal)).ToList();
        return resolution.Commands
            .Select((c, i) => (c, i, Group: IsDestructive(c) ? 1 : IsUndo(c) ? 2 : 0))
            .OrderBy(x => x.Group).ThenBy(x => x.i)
            .Select(x => Fill(x.c, x.Group == 1 ? destructiveValues ?? values : values, placeholders, caveats))
            .ToList();
    }

    // The lexicon writes the billing usage endpoints for a person (/users/{owner}/settings/billing/...). GitHub serves an
    // organization's on /organizations/{owner}/... (not orgs/), so a command filled in for an organization says that.
    private const string PersonBilling = "/users/{owner}/settings/billing", OrgBilling = "/organizations/{owner}/settings/billing";

    public static FilledCommand Fill(LexiconCommand command, IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, string> placeholders,
        IReadOnlyList<string>? caveats = null)
    {
        var destructive = IsDestructive(command);
        var source = command.Code;
        if (values.ContainsKey("{owner}") && values.TryGetValue("{owner_api}", out var api) && api.StartsWith("orgs/", StringComparison.Ordinal))
            source = source.Replace(PersonBilling, OrgBilling, StringComparison.Ordinal);
        var code = UsageLexicon.Placeholder().Replace(source, m =>
        {
            if (!values.TryGetValue(m.Value, out var v)) return m.Value;
            // In a registry path (ghcr.io/{owner}/{package}) the owner and the name go in lower case, as the lexicon's
            // own comments say. Only the value is lowered, never the command around it.
            var line = source[(source.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1)..m.Index];
            return InRegistryPath().IsMatch(line) ? v.ToLowerInvariant() : v;
        });
        // Belt and braces: nothing token-shaped is ever shown filled in. The lexicon itself carries none (its check says so).
        if (TokenLike().IsMatch(code) && !TokenLike().IsMatch(command.Code)) code = command.Code;
        var unfilled = UsageLexicon.Placeholder().Matches(code).Select(m => m.Value).Distinct(StringComparer.Ordinal)
            .Select(p => (p, placeholders.TryGetValue(p, out var means) ? means : "")).ToList();
        return new FilledCommand(command.Label, command.Shell, code, destructive,
            !destructive && command.Label.Contains("dry run", StringComparison.OrdinalIgnoreCase), unfilled,
            destructive ? caveats ?? [] : []);
    }

    /// <summary>A command for the page: HTML-encoded, with each placeholder still in it marked "fill in". Copying it gives the plain text.</summary>
    public static IHtmlContent Highlight(string code, IReadOnlyDictionary<string, string>? placeholders = null)
    {
        var html = new StringBuilder(code.Length + 64);
        var at = 0;
        foreach (Match m in UsageLexicon.Placeholder().Matches(code))
        {
            html.Append(WebUtility.HtmlEncode(code[at..m.Index]));
            var means = placeholders is not null && placeholders.TryGetValue(m.Value, out var w) && w.Length > 0 ? ": " + w : "";
            html.Append("<mark class=\"fill\" title=\"").Append(WebUtility.HtmlEncode("fill in" + means)).Append("\">").Append(WebUtility.HtmlEncode(m.Value)).Append("</mark>");
            at = m.Index + m.Length;
        }
        html.Append(WebUtility.HtmlEncode(code[at..]));
        return new HtmlString(html.ToString());
    }
}
