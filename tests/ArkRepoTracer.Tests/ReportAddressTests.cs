using ArkRepoTracer.Models;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Tests;

public class ReportAddressTests
{
    private static RepoRef Repo(string input) => new RepoReferenceParser().Parse(input).Repo!;

    [Theory]
    [InlineData("pallets/flask", "github/pallets/flask")]
    [InlineData("https://github.com/Pallets/Flask.git", "github/pallets/flask")]            // one folder whatever the case
    [InlineData("https://github.com/acme/.github", "github/acme/.github")]
    [InlineData("https://gitlab.com/group/sub/project", "gitlab/group/sub/project")]
    [InlineData("https://bitbucket.org/team/repo", "bitbucket/team/repo")]
    public void A_public_repository_is_filed_under_its_host_and_name(string input, string want)
    {
        Assert.Equal(want, ReportAddress.RepoKey(Repo(input)));
        Assert.True(ReportAddress.IsRepoKey(want));
    }

    [Fact]
    public void A_host_without_a_short_name_is_part_of_the_key()
    {
        var key = ReportAddress.RepoKey(Repo("https://code.example.org/team/repo.git"));

        Assert.Equal("git/code.example.org/team/repo", key);
        Assert.NotEqual(key, ReportAddress.RepoKey(Repo("https://other.example.org/team/repo.git")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a b")]
    [InlineData("naïve")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("trailing.")]
    [InlineData("a/b\\c")]
    [InlineData("")]
    public void A_name_that_cannot_be_a_folder_is_made_into_one_that_can(string raw)
    {
        var segment = ReportAddress.Segment(raw);

        Assert.Matches("^[a-z0-9._-]+$", segment);
        Assert.True(ReportAddress.IsRepoKey("git/" + segment), segment);
        Assert.Matches("[0-9a-f]{8}$", segment);   // changed names carry a hash of the original
    }

    [Fact]
    public void Two_names_that_clean_up_alike_do_not_share_a_folder()
    {
        Assert.NotEqual(ReportAddress.Segment("a b"), ReportAddress.Segment("a+b"));
        Assert.Equal("plain-name_1.2", ReportAddress.Segment("Plain-Name_1.2"));
    }

    [Fact]
    public void The_stamp_is_utc_to_five_decimals_of_a_second()
    {
        var at = new DateTimeOffset(2026, 12, 5, 16, 30, 15, TimeSpan.FromHours(2)).AddTicks(1234567);   // .1234567 s

        var stamp = ReportAddress.Stamp(ReportAddress.Truncate(at));

        Assert.Equal("20261205-143015-12345", stamp);
        Assert.True(ReportAddress.IsStamp(stamp));
        Assert.Equal(0, ReportAddress.Truncate(at).UtcTicks % ReportAddress.StampTicks);
    }

    [Theory]
    [InlineData("20261205-143015-1234")]      // four decimals
    [InlineData("20261305-143015-12345")]     // month 13
    [InlineData("20261205-250000-12345")]     // hour 25
    [InlineData("2026-12-05T14:30:15")]
    [InlineData("../20261205-143015-12345")]
    [InlineData(null)]
    public void Only_a_real_stamp_is_a_stamp(string? stamp) => Assert.False(ReportAddress.IsStamp(stamp));

    [Theory]
    [InlineData("github", "pallets/flask/report/20261205-143015-12345/report.html", "github/pallets/flask", "20261205-143015-12345", "report.html")]
    [InlineData("github", "Pallets/Flask/report/20261205-143015-12345/REPORT.HTML", "github/pallets/flask", "20261205-143015-12345", "report.html")]
    [InlineData("github", "pallets/flask/report/20261205-143015-12345/report.json", "github/pallets/flask", "20261205-143015-12345", "report.json")]
    [InlineData("github", "pallets/flask/report/20261205-143015-12345/fix/rotate-secrets.md", "github/pallets/flask", "20261205-143015-12345", "fix/rotate-secrets.md")]
    [InlineData("github", "pallets/flask/report/20261205-143015-12345/delete", "github/pallets/flask", "20261205-143015-12345", "delete")]
    [InlineData("github", "pallets/flask/report/20261205-143015-12345", "github/pallets/flask", "20261205-143015-12345", "")]
    [InlineData("github", "pallets/flask/ark-badge.svg", "github/pallets/flask", null, "ark-badge.svg")]
    [InlineData("github", "pallets/flask/ark-badge.js", "github/pallets/flask", null, "ark-badge.js")]
    [InlineData("github", "pallets/flask", "github/pallets/flask", null, "")]
    [InlineData("github", "pallets/flask/", "github/pallets/flask", null, "")]
    // A repository that is itself called "report" still reads the right way round.
    [InlineData("github", "acme/report/report/20261205-143015-12345/report.html", "github/acme/report", "20261205-143015-12345", "report.html")]
    [InlineData("gitlab", "group/sub/project/ark-badge.svg", "gitlab/group/sub/project", null, "ark-badge.svg")]
    [InlineData("private", "0123456789abcdef0123456789abcdef/ark-badge.svg", "private/0123456789abcdef0123456789abcdef", null, "ark-badge.svg")]
    public void An_address_is_read_back_into_what_it_asks_for(string root, string rest, string repoKey, string? stamp, string file)
    {
        Assert.Equal(new ReportTarget(repoKey, stamp, file), ReportAddress.Parse(root, rest));
    }

    [Theory]
    [InlineData("github", null)]                                                   // no repository
    [InlineData("github", "../../etc/passwd")]
    [InlineData("github", "acme/../../secret/ark-badge.svg")]
    [InlineData("github", "acme/repo/report/20261205-143015-12345/../../../x")]
    [InlineData("github", "acme/re po")]
    [InlineData("github", "acme/repo/report/20269999-143015-12345/report.html")]   // not a moment in time
    [InlineData("private", "not-a-key")]
    [InlineData("private", "0123456789abcdef0123456789abcdef/extra")]
    [InlineData("elsewhere", "acme/repo")]
    public void Anything_else_is_refused(string root, string? rest) => Assert.Null(ReportAddress.Parse(root, rest));

    [Fact]
    public void A_private_key_is_never_made_of_the_repository_name()
    {
        var key = ReportAddress.PrivateKey("0123456789abcdef0123456789abcdef");

        Assert.Equal("private/0123456789abcdef0123456789abcdef", key);
        Assert.True(ReportAddress.IsPrivateKey(key));
        Assert.False(ReportAddress.IsPrivateKey("github/private/repo"));
        Assert.Throws<ArgumentException>(() => ReportAddress.PrivateKey("acme/secret-project"));
    }
}
