using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ArkRepoTracer.Controllers;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>The usage lexicon the app ships: sound as shipped, served as shipped, and a broken copy caught without stopping anything.</summary>
public class UsageLexiconTests
{
    private static byte[] Shipped() => UsageLexicon.ReadEmbedded() ?? throw new InvalidOperationException("the lexicon is not embedded");

    [Fact]
    public void The_shipped_lexicon_passes_its_integrity_check()
    {
        var errors = UsageLexicon.Check(Shipped(), out var lex);

        Assert.Empty(errors);
        Assert.NotNull(lex);
        Assert.Equal(9, lex.Problems.Count);
        Assert.Equal(52, lex.Resolutions.Count);
        Assert.Equal(48, lex.Problems.Sum(p => p.Signals.Count));
        Assert.Equal(3, lex.Version);
        Assert.Equal(["recommend.shared-storage-artifacts", "recommend.shared-storage-packages"], lex.Recommendations.Select(r => r.Id));
        string[] placeholders = ["{owner}", "{owner_api}", "{package}", "{package_api}", "{package_type}", "{repo}", "{version_id}"];
        Assert.Equal(placeholders.Order(StringComparer.Ordinal), lex.Placeholders.Keys.Order(StringComparer.Ordinal));
        var lexicon = new UsageLexicon(NullLogger<UsageLexicon>.Instance);
        Assert.True(lexicon.IsValid);
        Assert.Equal(Shipped(), lexicon.Raw);
        // Every resolution a problem lists is there, and every one is listed by some problem.
        Assert.All(lex.Problems.SelectMany(p => p.Resolutions), id => Assert.True(lexicon.Resolutions.ContainsKey(id), id));
        Assert.All(lex.Resolutions, r => Assert.Contains(lex.Problems, p => p.Resolutions.Contains(r.Id)));
        // Every step of a recommendation leads to a resolution, and every recommendation starts with something to do whatever the look shows.
        Assert.All(lex.Recommendations.SelectMany(r => r.Steps), s => Assert.True(lexicon.Resolutions.ContainsKey(s.Resolution), s.Resolution));
        Assert.All(lex.Recommendations, r => Assert.Equal("always", r.Steps[0].When));
    }

    // SHA-256 of names that must never be in the file (the account, the owner, the repositories the research was done
    // on), so that this test does not carry them either. Matched against every hyphen-joined run of words in the file.
    private static readonly HashSet<string> Forbidden =
    [
        "7c30057a5b553715e58b2187d1345a139341fff921e35abea9837587299472df",
        "86d8ee87376856e947f1f6649290a0848ee672fd2c7f8e66732ee04dcef66f96",
        "52756dfe672246eee5f422acc81a7872d63d1c66eca33ec4b7d33bbde7a38b6b",
        "b91c1fc3890b4578cd92661df91616c881ecf31e40832ad06f0eea55764a9685",
        "adecc2d950b9ade06c8c5ac58b64f2b963e97e0f89e8dc505cb24b6437d3e974",
        "9b605d79f4ea8cf14be302d4de2458b7dc8caae1d53c9acb3e8071d1e91747d9",
    ];

    private static string Digest(string word) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(word)));

    internal static IEnumerable<string> ForbiddenNamesIn(string text, IReadOnlySet<string>? digests = null)
    {
        digests ??= Forbidden;
        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+(?:-[a-z0-9]+)*"))
        {
            var words = m.Value.Split('-');
            for (var i = 0; i < words.Length; i++)
                for (var j = i; j < words.Length; j++)
                {
                    var candidate = string.Join('-', words[i..(j + 1)]);
                    if (digests.Contains(Digest(candidate))) yield return candidate;
                }
        }
    }

    [Fact]
    public void The_lexicon_names_no_account_no_repository_and_carries_no_token()
    {
        var text = Encoding.UTF8.GetString(Shipped());

        Assert.Empty(ForbiddenNamesIn(text));
        Assert.DoesNotMatch(@"gh[pousr]_[A-Za-z0-9]{10,}|github_pat_[A-Za-z0-9_]{10,}", text);
    }

    [Fact]
    public void The_name_check_finds_a_name_inside_a_longer_one_in_any_case()
    {
        // Shown with made-up names, so the check is seen to work without writing a forbidden one down.
        var digests = new HashSet<string> { Digest("web-ui"), Digest("acme") };

        Assert.Equal(["acme", "web-ui"], ForbiddenNamesIn("Built by ACME: see my-Web-UI-kit.", digests).Order(StringComparer.Ordinal));
        Assert.Empty(ForbiddenNamesIn("acmes webui web ui", digests));
        Assert.All(Forbidden, d => Assert.Matches("^[0-9a-f]{64}$", d));
    }

    public static TheoryData<string, string> Breakages => new()
    {
        { "a repeated id", "problems[1].id = problems[0].id" },
        { "an unknown resolution", "problems[0].resolutions += no.such-resolution" },
        { "an undeclared placeholder", "resolutions[0].commands[0].code += {secret}" },
        { "a delete without its label", "the DESTRUCTIVE label taken off" },
        { "a source that is not https", "sources[0].url = javascript:" },
        { "a token in the text", "terms[0].means += token" },
        { "a raw package name in a REST path", "{package_api} -> {package}" },
        { "a missing key", "resolutions[0] without summary" },
        { "a resolution fixing an unknown cause", "resolutions[0].fixes += no-such-cause" },
        { "a bad enum", "resolutions[0].risk = extreme" },
        { "a recommendation step leading nowhere", "recommendations[0].steps[0].resolution = no.such-resolution" },
        { "a step whose condition the app cannot tell", "recommendations[0].steps[0].when = sometimes" },
        { "two recommendations for one half", "recommendations[1].for = recommendations[0].for" },
        { "an unpaired backtick", "recommendations[0].steps[0].how += `" },
        { "a recommendation using an undeclared variable", "recommendations[0].why += {nope}" },
        { "a variable the app cannot fill", "variables += nope" },
        { "a variable whose otherwise wording is not plain words", "variables[0].otherwise += {owner}" },
        { "a brace in a recommendation that is not a variable", "recommendations[0].expect += {" },
        { "a variable needing an access the app does not know", "variables[0].needs = admin" },
        { "two variables with one id", "variables[1].id = variables[0].id" },
        { "a variable with a missing key", "variables[0] without otherwise" },
    };

    private static byte[] Break(string how)
    {
        var root = JsonNode.Parse(Shipped())!.AsObject();
        var problems = root["problems"]!.AsArray();
        var resolutions = root["resolutions"]!.AsArray();
        IEnumerable<JsonObject> Commands() => resolutions.SelectMany(r => r!["commands"]!.AsArray()).Select(c => c!.AsObject());
        switch (how)
        {
            case "problems[1].id = problems[0].id": problems[1]!["id"] = problems[0]!["id"]!.GetValue<string>(); break;
            case "problems[0].resolutions += no.such-resolution": problems[0]!["resolutions"]!.AsArray().Add("no.such-resolution"); break;
            case "resolutions[0].commands[0].code += {secret}":
                var first = Commands().First();
                first["code"] = first["code"]!.GetValue<string>() + " {secret}";
                break;
            case "the DESTRUCTIVE label taken off":
                var deleting = Commands().First(c => c["label"]!.GetValue<string>().StartsWith("DESTRUCTIVE", StringComparison.Ordinal) &&
                                                     UsageLexicon.DestructiveCode(c["code"]!.GetValue<string>()));
                deleting["label"] = "Tidy up";
                break;
            case "sources[0].url = javascript:": root["sources"]![0]!["url"] = "javascript:alert(1)"; break;
            case "terms[0].means += token": root["terms"]![0]!["means"] = "See " + Fake.GitHubToken(61); break;
            case "{package_api} -> {package}":
                var rest = Commands().First(c => c["code"]!.GetValue<string>().Contains("/packages/{package_type}/{package_api}", StringComparison.Ordinal));
                rest["code"] = rest["code"]!.GetValue<string>().Replace("{package_api}", "{package}");
                break;
            case "resolutions[0] without summary": resolutions[0]!.AsObject().Remove("summary"); break;
            case "resolutions[0].fixes += no-such-cause": resolutions[0]!["fixes"]!.AsArray().Add("no-such-cause"); break;
            case "resolutions[0].risk = extreme": resolutions[0]!["risk"] = "extreme"; break;
            case "recommendations[0].steps[0].resolution = no.such-resolution": root["recommendations"]![0]!["steps"]![0]!["resolution"] = "no.such-resolution"; break;
            case "recommendations[0].steps[0].when = sometimes": root["recommendations"]![0]!["steps"]![0]!["when"] = "sometimes"; break;
            case "recommendations[1].for = recommendations[0].for": root["recommendations"]![1]!["for"] = root["recommendations"]![0]!["for"]!.GetValue<string>(); break;
            case "recommendations[0].steps[0].how += `":
                var firstStep = root["recommendations"]![0]!["steps"]![0]!;
                firstStep["how"] = firstStep["how"]!.GetValue<string>() + " `retention-days";
                break;
            case "recommendations[0].why += {nope}": root["recommendations"]![0]!["why"] = root["recommendations"]![0]!["why"]!.GetValue<string>() + " See {nope}."; break;
            case "variables += nope":
                root["variables"]!.AsArray().Add(new JsonObject { ["id"] = "nope", ["means"] = "Nothing.", ["otherwise"] = "nothing", ["needs"] = "none" });
                break;
            case "variables[0].otherwise += {owner}": root["variables"]![0]!["otherwise"] = "the {owner}"; break;
            case "recommendations[0].expect += {": root["recommendations"]![0]!["expect"] = root["recommendations"]![0]!["expect"]!.GetValue<string>() + " {Top}"; break;
            case "variables[0].needs = admin": root["variables"]![0]!["needs"] = "admin"; break;
            case "variables[1].id = variables[0].id": root["variables"]![1]!["id"] = root["variables"]![0]!["id"]!.GetValue<string>(); break;
            case "variables[0] without otherwise": root["variables"]![0]!.AsObject().Remove("otherwise"); break;
            default: throw new ArgumentOutOfRangeException(nameof(how));
        }
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    [Fact]
    public void A_recommendations_code_is_shown_as_code_and_everything_else_is_encoded()
    {
        var html = UsageLexicon.Inline("Add `if: a != 'b'` to <the step> & save.").ToString();

        Assert.StartsWith("Add <code>if: a != ", html);
        Assert.Contains("</code> to &lt;the step&gt; &amp; save.", html);
        Assert.DoesNotContain("<the step>", html);
        Assert.DoesNotContain("`", html);
    }

    [Theory]
    [MemberData(nameof(Breakages))]
    public void A_broken_copy_is_caught(string what, string how)
    {
        var errors = UsageLexicon.Check(Break(how), out _);

        Assert.True(errors.Count > 0, what);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("not json")]
    [InlineData("broken")]
    public void A_lexicon_that_fails_logs_one_warning_drops_the_findings_and_stops_nothing(string kind)
    {
        var logs = new List<string>();
        byte[]? raw = kind switch
        {
            "missing" => null,
            "not json" => "{ this is not json"u8.ToArray(),
            _ => Break("problems[0].resolutions += no.such-resolution"),
        };

        var lexicon = new UsageLexicon(raw, new ListLogger<UsageLexicon>(logs));

        Assert.False(lexicon.IsValid);
        Assert.NotEmpty(lexicon.Errors);
        Assert.Single(logs);
        Assert.StartsWith("Warning: The usage lexicon failed its integrity check", logs[0]);

        var reading = new UsageReading(OwnerLikeLook());
        var findings = UsageFindings.Evaluate(reading, lexicon);
        Assert.False(findings.Available);
        Assert.Empty(findings.Findings);
        Assert.Contains("integrity check", findings.Unavailable);
        // The record is still given, with the facts and without findings.
        var record = Encoding.UTF8.GetString(UsageRecord.Serialize(reading, findings, lexicon));
        Assert.Contains("\"findings_unavailable\"", record);
    }

    [Fact]
    public void The_lexicon_is_served_byte_for_byte()
    {
        var lexicon = new UsageLexicon(NullLogger<UsageLexicon>.Instance);
        var home = new HomeController(new ReportStore(Path.Combine(Path.GetTempPath(), "ark-rt-lexicon-" + Guid.NewGuid().ToString("N")), new TracerOptions(), 30,
            NullLogger<ReportStore>.Instance), Options.Create(new GitHubOptions()), new GitHubGrants(new MemoryCache(new MemoryCacheOptions())), lexicon);

        var file = Assert.IsType<FileContentResult>(home.UsageLexiconJson());
        Assert.Equal("application/json; charset=utf-8", file.ContentType);
        Assert.Equal(Shipped(), file.FileContents);
        Assert.Same(lexicon, Assert.IsType<ViewResult>(home.UsageMethod()).Model);

        var missing = new HomeController(new ReportStore(Path.Combine(Path.GetTempPath(), "ark-rt-lexicon-" + Guid.NewGuid().ToString("N")), new TracerOptions(), 30,
            NullLogger<ReportStore>.Instance), Options.Create(new GitHubOptions()), new GitHubGrants(new MemoryCache(new MemoryCacheOptions())),
            new UsageLexicon(null, NullLogger.Instance));
        Assert.IsType<NotFoundResult>(missing.UsageLexiconJson());
    }

    /// <summary>A look like the owner's, built without any call: see <see cref="UsageFindingsTests"/>.</summary>
    private static UsageSnapshot OwnerLikeLook() => UsageFindingsTests.OwnerLike().GetAwaiter().GetResult().Look;
}
