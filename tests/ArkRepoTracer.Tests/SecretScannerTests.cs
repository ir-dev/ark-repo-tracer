using ArkRepoTracer.Analysis;

namespace ArkRepoTracer.Tests;

public class SecretScannerTests
{
    private static List<(SecretRule Rule, string Value)> Scan(string line)
    {
        var found = new List<(SecretRule, string)>();
        SecretScanner.Scan(line, (rule, value) => found.Add((rule, value)));
        return found;
    }

    [Fact]
    public void A_github_token_is_found_whole()
    {
        var token = Fake.GitHubToken();

        var hit = Assert.Single(Scan($"    headers = {{'Authorization': 'token {token}'}}"));

        Assert.Equal("github-token", hit.Rule.Id);
        Assert.Equal("critical", hit.Rule.Severity);
        Assert.Equal(token, hit.Value);
    }

    [Fact]
    public void An_aws_key_id_is_found_but_the_documented_example_is_not()
    {
        var hit = Assert.Single(Scan($"aws_access_key_id = {Fake.AwsKeyId()}"));
        Assert.Equal("aws-access-key", hit.Rule.Id);

        Assert.Empty(Scan("aws_access_key_id = " + "AK" + "IA" + "IOSFODNN7" + "EXAMPLE"));
    }

    [Fact]
    public void A_stripe_live_key_is_found()
    {
        Assert.Contains(Scan($"STRIPE_KEY=\"{Fake.StripeKey()}\""), h => h.Rule.Id == "stripe-key");
    }

    [Fact]
    public void A_private_key_header_is_found()
    {
        var line = "-----BEGIN " + "RSA PRIVATE" + " KEY-----";

        Assert.Contains(Scan(line), h => h.Rule.Id == "private-key");
    }

    [Fact]
    public void A_connection_string_password_is_found()
    {
        var password = Fake.Password();

        var hits = Scan($"\"Default\": \"Server=db.internal;Database=app;User ID=app;Password={password};\"");

        Assert.Contains(hits, h => h.Rule.Id == "connection-string" && h.Value == password);
    }

    [Fact]
    public void A_password_inside_a_url_is_found()
    {
        var password = Fake.Password(11);

        Assert.Contains(Scan($"DATABASE_URL=postgres://app:{password}@db.internal:5432/app"), h => h.Rule.Id == "url-credentials");
    }

    [Theory]
    [InlineData("password = \"changeme\"")]
    [InlineData("password = \"<your-password-here>\"")]
    [InlineData("api_key = \"xxxxxxxxxxxxxxxxxxxx\"")]
    [InlineData("secret = os.environ[\"APP_SECRET\"]")]
    [InlineData("password: ${{ secrets.DB_PASSWORD }}")]
    [InlineData("token = get_token(request)")]
    [InlineData("const password = props.password;")]
    [InlineData("Server=localhost;Database=app;User ID=sa;Password=${DB_PASSWORD};")]
    public void Placeholders_and_lookups_are_not_reported(string line)
    {
        Assert.Empty(Scan(line));
    }

    [Theory]
    [InlineData("def handle(request):")]
    [InlineData("    return render_template('index.html', title=title)")]
    [InlineData("")]
    [InlineData("import os, sys, json")]
    public void Ordinary_code_is_not_reported(string line)
    {
        Assert.Empty(Scan(line));
    }

    [Fact]
    public void A_mask_shows_a_short_lead_and_the_length_and_nothing_else()
    {
        var token = Fake.GitHubToken();
        var rule = SecretScanner.Rules.Single(r => r.Id == "github-token");

        var masked = SecretScanner.Mask(rule, token);

        Assert.StartsWith(token[..4], masked);
        Assert.Contains($"({token.Length} chars)", masked);
        Assert.DoesNotContain(token, masked);
        Assert.DoesNotContain(token[..6], masked);
        Assert.DoesNotContain(token[^6..], masked);
    }

    [Fact]
    public void No_mask_ever_shows_more_than_a_quarter_of_a_value()
    {
        foreach (var rule in SecretScanner.Rules.Where(r => r.Id != "private-key"))
            for (var length = 1; length <= 80; length++)
            {
                var value = Fake.Chars(length, length);
                var masked = SecretScanner.Mask(rule, value);
                var shown = masked[..masked.IndexOf('•')];

                Assert.True(shown.Length <= length / 4, $"{rule.Id} showed {shown.Length} of {length}");
                Assert.True(shown.Length <= 4);
            }
    }

    [Fact]
    public void A_very_long_line_is_cut_short_rather_than_scanned_forever()
    {
        var line = new string('a', 200_000) + " " + Fake.GitHubToken();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Scan(line);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("aaaaaaaaaaaaaaaa", false)]
    [InlineData("password", false)]
    [InlineData("abc", false)]
    public void Looks_real_rejects_the_obvious(string value, bool expected)
    {
        Assert.Equal(expected, SecretScanner.LooksReal(value));
    }

    [Fact]
    public void Looks_real_accepts_a_varied_value()
    {
        Assert.True(SecretScanner.LooksReal(Fake.Password()));
    }
}

public class LineSignalsTests
{
    [Theory]
    [InlineData("    # TODO: handle the empty case", LineFlag.Todo)]
    [InlineData("// FIXME this leaks", LineFlag.Fixme)]
    [InlineData("/* HACK: until the API is fixed */", LineFlag.Hack)]
    public void Debt_markers_are_seen(string line, LineFlag expected)
    {
        Assert.True(LineSignals.Classify(line, false, out _).HasFlag(expected));
    }

    [Theory]
    [InlineData("x = load()  # type: ignore", "Python type: ignore")]
    [InlineData("#pragma warning disable CS8618", "C# pragma")]
    [InlineData("// eslint-disable-next-line no-console", "ESLint")]
    [InlineData("// @ts-ignore", "TypeScript")]
    public void Silenced_warnings_are_named(string line, string kind)
    {
        var flags = LineSignals.Classify(line, false, out var found);

        Assert.True(flags.HasFlag(LineFlag.Suppression));
        Assert.Equal(kind, found);
    }

    [Theory]
    [InlineData("@pytest.mark.skip(reason=\"flaky\")", false)]
    [InlineData("    it.skip('saves the form', () => {", false)]
    [InlineData("[Fact(Skip = \"later\")]", false)]
    [InlineData("    [Ignore(\"slow\")]", true)]
    public void Skipped_tests_are_seen(string line, bool testPath)
    {
        Assert.True(LineSignals.Classify(line, testPath, out _).HasFlag(LineFlag.SkippedTest));
    }

    [Fact]
    public void Conflict_markers_are_seen()
    {
        Assert.True(LineSignals.Classify("<<<<<<< HEAD", false, out _).HasFlag(LineFlag.ConflictStart));
        Assert.True(LineSignals.Classify(">>>>>>> feature/login", false, out _).HasFlag(LineFlag.ConflictEnd));
    }

    [Theory]
    [InlineData("total = price * quantity")]
    [InlineData("The method todoList() returns everything")]
    [InlineData("")]
    public void Ordinary_lines_carry_no_flag(string line)
    {
        Assert.Equal(LineFlag.None, LineSignals.Classify(line, false, out _));
    }
}
