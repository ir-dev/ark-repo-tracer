using System.Buffers;
using System.Text.RegularExpressions;

namespace ArkRepoTracer.Analysis;

/// <param name="Severity">critical | high | medium | low</param>
/// <param name="Keywords">A line is only tested against the pattern when it contains one of these (case-insensitive).</param>
/// <param name="Group">The capture group that holds the secret itself (0 = whole match).</param>
public sealed record SecretRule(string Id, string Name, string Severity, Regex Pattern, string[] Keywords, int Group = 0, bool Generic = false);

/// <summary>
/// Finds credentials in a line of text. Provider-specific rules match on the documented shape of each token;
/// the generic rule (a quoted value assigned to something called password, secret, api key …) is filtered by
/// entropy and by a placeholder list, because that is where false alarms come from.
/// </summary>
public static class SecretScanner
{
    private const RegexOptions Opts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);

    private static Regex R(string pattern, RegexOptions extra = RegexOptions.None) => new(pattern, Opts | extra, Limit);

    public static readonly SecretRule[] Rules =
    [
        new("private-key", "Private key", "critical",
            R(@"-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP |ENCRYPTED )?PRIVATE KEY(?: BLOCK)?-----"), ["PRIVATE KEY"]),
        new("aws-access-key", "AWS access key id", "high",
            R(@"\b((?:AKIA|ASIA|ABIA|ACCA)[A-Z2-7]{16})\b"), ["AKIA", "ASIA", "ABIA", "ACCA"], 1),
        new("aws-secret-key", "AWS secret access key", "critical",
            R(@"aws.{0,24}(?:secret|sk).{0,24}?['""\s:=]+([A-Za-z0-9/+]{40})(?![A-Za-z0-9/+=])", RegexOptions.IgnoreCase), ["aws"], 1),
        new("github-token", "GitHub token", "critical",
            R(@"\b(gh[pousr]_[A-Za-z0-9]{36,255})\b"), ["ghp_", "gho_", "ghu_", "ghs_", "ghr_"], 1),
        new("github-fine-grained", "GitHub fine-grained token", "critical",
            R(@"\b(github_pat_[A-Za-z0-9_]{60,255})\b"), ["github_pat_"], 1),
        new("gitlab-token", "GitLab token", "critical",
            R(@"\b(gl(?:pat|dt|rt|cbt|ptt)-[A-Za-z0-9_\-]{20,})"), ["glpat-", "gldt-", "glrt-", "glcbt-", "glptt-"], 1),
        new("slack-token", "Slack token", "high",
            R(@"\b(xox[baprse]-[A-Za-z0-9\-]{10,})"), ["xoxb-", "xoxa-", "xoxp-", "xoxr-", "xoxs-", "xoxe-"], 1),
        new("slack-webhook", "Slack webhook", "high",
            R(@"(https://hooks\.slack\.com/services/T[A-Za-z0-9_]+/B[A-Za-z0-9_]+/[A-Za-z0-9_]{20,})"), ["hooks.slack.com"], 1),
        new("stripe-key", "Stripe live key", "critical",
            R(@"\b((?:sk|rk)_live_[A-Za-z0-9]{20,})\b"), ["sk_live_", "rk_live_"], 1),
        new("google-api-key", "Google API key", "high",
            R(@"\b(AIza[0-9A-Za-z_\-]{35})(?![0-9A-Za-z_\-])"), ["AIza"], 1),
        new("google-oauth-secret", "Google OAuth client secret", "high",
            R(@"\b(GOCSPX-[A-Za-z0-9_\-]{28})(?![A-Za-z0-9_\-])"), ["GOCSPX-"], 1),
        new("anthropic-key", "Anthropic API key", "critical",
            R(@"\b(sk-ant-[A-Za-z0-9_\-]{40,})"), ["sk-ant-"], 1),
        new("openai-key", "OpenAI API key", "critical",
            R(@"\b(sk-(?:proj-|svcacct-)?[A-Za-z0-9_\-]{20,}T3BlbkFJ[A-Za-z0-9_\-]{20,})"), ["T3BlbkFJ"], 1),
        new("npm-token", "npm access token", "critical",
            R(@"\b(npm_[A-Za-z0-9]{36})\b"), ["npm_"], 1),
        new("pypi-token", "PyPI upload token", "critical",
            R(@"\b(pypi-AgEIcHlwaS5vcmc[A-Za-z0-9_\-]{50,})"), ["pypi-AgEIcHlwaS5vcmc"], 1),
        new("nuget-key", "NuGet API key", "critical",
            R(@"\b(oy2[a-z0-9]{43})\b"), ["oy2"], 1),
        new("sendgrid-key", "SendGrid API key", "high",
            R(@"\b(SG\.[A-Za-z0-9_\-]{22}\.[A-Za-z0-9_\-]{43})"), ["SG."], 1),
        new("mailgun-key", "Mailgun API key", "high",
            R(@"mailgun.{0,40}\b(key-[0-9a-f]{32})\b", RegexOptions.IgnoreCase), ["mailgun"], 1),
        new("twilio-key", "Twilio API key", "high",
            R(@"twilio.{0,40}\b(SK[0-9a-fA-F]{32})\b", RegexOptions.IgnoreCase), ["twilio"], 1),
        new("azure-storage-key", "Azure storage account key", "critical",
            R(@"AccountKey=([A-Za-z0-9+/]{86}==)"), ["AccountKey="], 1),
        new("azure-sas", "Azure shared access signature", "high",
            R(@"[?&]sig=([A-Za-z0-9%+/]{40,}(?:%3D|=))", RegexOptions.IgnoreCase), ["sig="], 1),
        new("digitalocean-token", "DigitalOcean token", "critical",
            R(@"\b(do[por]_v1_[a-f0-9]{64})\b"), ["dop_v1_", "doo_v1_", "dor_v1_"], 1),
        new("telegram-bot", "Telegram bot token", "high",
            R(@"\b(\d{8,10}:AA[A-Za-z0-9_\-]{33})(?![A-Za-z0-9_\-])"), [":AA"], 1),
        new("jwt", "JSON Web Token", "medium",
            R(@"\b(eyJ[A-Za-z0-9_\-]{12,}\.eyJ[A-Za-z0-9_\-]{12,}\.[A-Za-z0-9_\-]{16,})"), ["eyJ"], 1),
        new("connection-string", "Database connection string with password", "high",
            R(@"(?:Server|Data Source|Host|User ID|Uid)\s*=[^""'\n]{0,200}?(?:Password|Pwd)\s*=\s*([^;""'\s]{6,})", RegexOptions.IgnoreCase),
            ["Password=", "Pwd=", "Password =", "Pwd ="], 1, Generic: true),
        new("url-credentials", "Password inside a URL", "high",
            R(@"\b[a-z][a-z0-9+.\-]{1,15}://[^/\s:@'""<>{}$]{1,64}:([^/\s:@'""<>{}$]{6,64})@[A-Za-z0-9.\-]{3,}", RegexOptions.IgnoreCase),
            ["://"], 1, Generic: true),
        new("hardcoded-credential", "Hard-coded credential", "medium",
            R(@"\b(?:password|passwd|pwd|secret|api[_\-]?key|apikey|access[_\-]?token|auth[_\-]?token|client[_\-]?secret|private[_\-]?key|secret[_\-]?key)\b[""']?\s*(?::|=|=>|:=)\s*[""']([^""'\s]{8,120})[""']", RegexOptions.IgnoreCase),
            ["password", "passwd", "pwd", "secret", "api_key", "api-key", "apikey", "access_token", "access-token", "auth_token", "auth-token", "private_key", "private-key"],
            1, Generic: true),
    ];

    private static readonly SearchValues<string> AnyKeyword =
        SearchValues.Create(Rules.SelectMany(r => r.Keywords).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparison.OrdinalIgnoreCase);

    private static readonly string[] Placeholders =
    [
        "example", "sample", "changeme", "change_me", "change-me", "placeholder", "your", "dummy", "fake", "xxxx", "0000", "1234",
        "todo", "redacted", "password", "passw0rd", "secret", "<", ">", "{", "}", "$", "%", "*", "...", "insert", "enter", "replace",
        "test", "foobar", "foo", "localhost", "abcdef", "null", "none", "undefined", "process.env", "getenv", "config.", "settings.",
        "user:pass", "username", "hunter2", "letmein", "qwerty", "admin", "default", "demo",
    ];

    public const int MaxLineLength = 4000;

    /// <summary>Scans one added line. <paramref name="sink"/> is called once per match with the rule and the secret's text.</summary>
    public static void Scan(ReadOnlySpan<char> line, Action<SecretRule, string> sink)
    {
        if (line.Length < 12) return;
        if (line.Length > MaxLineLength) line = line[..MaxLineLength];
        if (!line.ContainsAny(AnyKeyword)) return;

        string? text = null;
        foreach (var rule in Rules)
        {
            var hit = false;
            foreach (var keyword in rule.Keywords)
                if (line.Contains(keyword, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
            if (!hit) continue;

            text ??= line.ToString();
            try
            {
                foreach (Match m in rule.Pattern.Matches(text))
                {
                    var value = m.Groups[rule.Group].Value;
                    if (rule.Generic && !LooksReal(value)) continue;
                    if (rule.Id == "aws-access-key" && value.EndsWith("EXAMPLE", StringComparison.Ordinal)) continue;
                    if (rule.Id == "jwt" && value.Length < 60) continue;
                    sink(rule, value);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A pathological line: skip the rule for this line rather than stall the trace.
            }
        }
    }

    /// <summary>Tells a real-looking value from a placeholder: enough variety, and nothing from the placeholder list.</summary>
    public static bool LooksReal(string value)
    {
        if (value.Length < 6) return false;
        foreach (var p in Placeholders)
            if (value.Contains(p, StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Distinct().Count() < 5) return false;
        return Entropy(value) >= 3.0;
    }

    public static double Entropy(string value)
    {
        Span<int> counts = stackalloc int[128];
        var other = 0;
        foreach (var c in value)
        {
            if (c < 128) counts[c]++;
            else other++;
        }
        double h = 0, n = value.Length;
        foreach (var c in counts)
            if (c > 0) h -= c / n * Math.Log2(c / n);
        if (other > 0) h -= other / n * Math.Log2(other / n);
        return h;
    }

    /// <summary>What a report may show of a secret: a short lead (never more than a quarter of it) and its length.</summary>
    public static string Mask(SecretRule rule, string value)
    {
        if (rule.Id == "private-key") return value;   // the BEGIN line is a marker, not key material
        var show = Math.Min(rule.Generic ? 2 : 4, value.Length / 4);
        return $"{value[..show]}{new string('•', Math.Min(8, value.Length - show))} ({value.Length} chars)";
    }
}

[Flags]
public enum LineFlag { None = 0, Todo = 1, Fixme = 2, Hack = 4, Suppression = 8, SkippedTest = 16, ConflictStart = 32, ConflictEnd = 64 }

/// <summary>Cheap line-level signals shared by the history pass and the HEAD pass: debt markers, silenced warnings, skipped tests.</summary>
public static class LineSignals
{
    private static readonly (string Needle, string Kind)[] SuppressionNeedles =
    [
        ("#pragma warning disable", "C# pragma"), ("[SuppressMessage", "C# SuppressMessage"), ("ReSharper disable", "ReSharper"),
        ("eslint-disable", "ESLint"), ("@ts-ignore", "TypeScript"), ("@ts-nocheck", "TypeScript"), ("@ts-expect-error", "TypeScript"),
        ("tslint:disable", "TSLint"), ("# noqa", "Python noqa"), ("# type: ignore", "Python type: ignore"), ("pylint: disable", "Pylint"),
        ("# nosec", "Bandit nosec"), ("@SuppressWarnings", "Java SuppressWarnings"), ("@Suppress(", "Kotlin Suppress"), ("NOSONAR", "Sonar"),
        ("NOLINT", "clang-tidy"), ("//nolint", "golangci-lint"), ("rubocop:disable", "RuboCop"), ("#[allow(", "Rust allow"),
        ("#![allow(", "Rust allow"), ("phpcs:ignore", "PHPCS"), ("phpcs:disable", "PHPCS"), ("noinspection", "JetBrains"),
        ("istanbul ignore", "Coverage ignore"), ("pragma: no cover", "Coverage ignore"), ("c8 ignore", "Coverage ignore"),
        ("stylelint-disable", "Stylelint"), ("swiftlint:disable", "SwiftLint"), ("# shellcheck disable", "ShellCheck"),
    ];

    private static readonly string[] SkipAnywhere =
    [
        "@pytest.mark.skip", "@unittest.skip", "it.skip(", "describe.skip(", "test.skip(", "xdescribe(", "Fact(Skip", "Theory(Skip",
        "@Disabled", "t.Skip(", "#[ignore]", "pytest.skip(", "@pytest.mark.xfail",
    ];

    private static readonly string[] SkipInTests = ["[Ignore]", "[Ignore(", "@Ignore", "xit(", "xtest(", "[Explicit", "pending("];

    private static readonly SearchValues<string> Interesting = SearchValues.Create(
        new[] { "TODO", "FIXME", "HACK", "XXX", "<<<<<<< ", ">>>>>>> " }
            .Concat(SuppressionNeedles.Select(s => s.Needle)).Concat(SkipAnywhere).Concat(SkipInTests).ToArray(),
        StringComparison.Ordinal);

    public static LineFlag Classify(ReadOnlySpan<char> line, bool testPath, out string? suppressionKind)
    {
        suppressionKind = null;
        if (line.Length > SecretScanner.MaxLineLength) line = line[..SecretScanner.MaxLineLength];
        if (!line.ContainsAny(Interesting)) return LineFlag.None;

        var flags = LineFlag.None;
        if (HasWord(line, "TODO")) flags |= LineFlag.Todo;
        if (HasWord(line, "FIXME")) flags |= LineFlag.Fixme;
        if (HasWord(line, "HACK") || HasWord(line, "XXX")) flags |= LineFlag.Hack;
        if (line.StartsWith("<<<<<<< ", StringComparison.Ordinal)) flags |= LineFlag.ConflictStart;
        if (line.StartsWith(">>>>>>> ", StringComparison.Ordinal)) flags |= LineFlag.ConflictEnd;

        foreach (var (needle, kind) in SuppressionNeedles)
        {
            if (!line.Contains(needle, StringComparison.Ordinal)) continue;
            flags |= LineFlag.Suppression;
            suppressionKind = kind;
            break;
        }
        foreach (var needle in SkipAnywhere)
            if (line.Contains(needle, StringComparison.Ordinal)) { flags |= LineFlag.SkippedTest; break; }
        if (testPath && (flags & LineFlag.SkippedTest) == 0)
            foreach (var needle in SkipInTests)
                if (line.Contains(needle, StringComparison.Ordinal)) { flags |= LineFlag.SkippedTest; break; }
        return flags;
    }

    private static bool HasWord(ReadOnlySpan<char> line, string word)
    {
        var from = 0;
        while (from < line.Length)
        {
            var i = line[from..].IndexOf(word, StringComparison.Ordinal);
            if (i < 0) return false;
            i += from;
            var before = i == 0 || !char.IsLetterOrDigit(line[i - 1]) && line[i - 1] != '_';
            var end = i + word.Length;
            var after = end >= line.Length || !char.IsLetterOrDigit(line[end]) && line[end] != '_';
            if (before && after) return true;
            from = i + word.Length;
        }
        return false;
    }
}
