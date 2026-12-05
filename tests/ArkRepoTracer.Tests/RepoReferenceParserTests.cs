using ArkRepoTracer.Models;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Tests;

public class RepoReferenceParserTests
{
    private readonly RepoReferenceParser _parser = new();

    [Theory]
    [InlineData("pallets/flask")]
    [InlineData("  pallets/flask  ")]
    [InlineData("github.com/pallets/flask")]
    [InlineData("https://github.com/pallets/flask")]
    [InlineData("https://github.com/pallets/flask.git")]
    [InlineData("https://github.com/pallets/flask/")]
    [InlineData("http://github.com/pallets/flask")]
    [InlineData("https://www.github.com/pallets/flask")]
    [InlineData("git@github.com:pallets/flask.git")]
    [InlineData("ssh://git@github.com/pallets/flask.git")]
    [InlineData("git://github.com/pallets/flask.git")]
    [InlineData("git clone https://github.com/pallets/flask.git")]
    [InlineData("git clone --depth 1 git@github.com:pallets/flask.git my-folder")]
    [InlineData("gh repo clone pallets/flask")]
    [InlineData("$ git clone https://github.com/pallets/flask")]
    [InlineData("[Flask](https://github.com/pallets/flask)")]
    [InlineData("https://github.com/pallets/flask/issues/123")]
    [InlineData("https://github.com/pallets/flask/pull/5#discussion_r1")]
    [InlineData("https://github.com/pallets/flask?tab=readme-ov-file")]
    [InlineData("https://raw.githubusercontent.com/pallets/flask/main/README.md")]
    [InlineData("https://api.github.com/repos/pallets/flask")]
    [InlineData("github:pallets/flask")]
    public void Every_way_of_writing_a_github_repository_is_the_same_repository(string input)
    {
        var outcome = _parser.Parse(input);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(RepoProvider.GitHub, outcome.Repo!.Provider);
        Assert.Equal("github.com", outcome.Repo.Host);
        Assert.Equal("pallets/flask", outcome.Repo.Path);
        Assert.Equal("https://github.com/pallets/flask.git", outcome.Repo.CloneUrl);
        Assert.Null(outcome.EmbeddedCredential);
    }

    [Theory]
    [InlineData("https://github.com/pallets/flask/tree/stable", "stable")]
    [InlineData("https://github.com/pallets/flask/blob/2.3.x/src/flask/app.py", "2.3.x")]
    [InlineData("pallets/flask@stable", "stable")]
    [InlineData("pallets/flask#stable", "stable")]
    [InlineData("git clone -b stable https://github.com/pallets/flask.git", "stable")]
    [InlineData("git clone --branch stable https://github.com/pallets/flask.git", "stable")]
    public void A_branch_named_in_the_text_is_kept(string input, string branch)
    {
        var outcome = _parser.Parse(input);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("pallets/flask", outcome.Repo!.Path);
        Assert.Equal(branch, outcome.Repo.Branch);
    }

    [Theory]
    [InlineData("https://gitlab.com/gitlab-org/gitlab-runner", "gitlab-org/gitlab-runner")]
    [InlineData("https://gitlab.com/group/sub/project/-/tree/main/src", "group/sub/project")]
    [InlineData("https://gitlab.com/group/sub/project/-/merge_requests/4", "group/sub/project")]
    [InlineData("git@gitlab.com:group/sub/project.git", "group/sub/project")]
    public void Gitlab_groups_and_subgroups_are_kept_whole(string input, string path)
    {
        var outcome = _parser.Parse(input);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(RepoProvider.GitLab, outcome.Repo!.Provider);
        Assert.Equal(path, outcome.Repo.Path);
        Assert.Equal($"https://gitlab.com/{path}.git", outcome.Repo.CloneUrl);
    }

    [Theory]
    [InlineData("https://bitbucket.org/atlassian/python-bitbucket/src/master/", RepoProvider.Bitbucket, "bitbucket.org")]
    [InlineData("https://dev.azure.com/org/project/_git/repo", RepoProvider.AzureDevOps, "dev.azure.com")]
    [InlineData("https://gist.github.com/someone/0123456789abcdef0123", RepoProvider.Gist, "gist.github.com")]
    [InlineData("https://git.example.org/team/tools.git", RepoProvider.Generic, "git.example.org")]
    public void Other_hosts_are_recognised(string input, RepoProvider provider, string host)
    {
        var outcome = _parser.Parse(input);

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(provider, outcome.Repo!.Provider);
        Assert.Equal(host, outcome.Repo.Host);
        Assert.StartsWith("https://", outcome.Repo.CloneUrl);
    }

    [Fact]
    public void A_number_alone_is_a_github_repository_id()
    {
        var outcome = _parser.Parse("596892");

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(RepoProvider.GitHub, outcome.Repo!.Provider);
        Assert.Equal(596892, outcome.Repo.NumericId);
    }

    [Fact]
    public void A_credential_in_the_link_is_lifted_out_and_never_stays_in_a_url()
    {
        var token = Fake.GitHubToken();

        var outcome = _parser.Parse($"https://someone:{token}@github.com/acme/private-thing.git");

        Assert.True(outcome.Ok, outcome.Error);
        Assert.NotNull(outcome.EmbeddedCredential);
        Assert.Equal(token, outcome.EmbeddedCredential!.Secret);
        Assert.Equal("someone", outcome.EmbeddedCredential.Username);
        Assert.Equal("https://github.com/acme/private-thing.git", outcome.Repo!.CloneUrl);
        Assert.DoesNotContain(token, outcome.Repo.WebUrl);
        Assert.DoesNotContain(token, outcome.Repo.ToString());
        Assert.DoesNotContain(token, string.Join(" ", outcome.Notes));
        Assert.DoesNotContain(token, outcome.EmbeddedCredential.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("hello world")]
    [InlineData("ext::sh -c id")]
    [InlineData("--upload-pack=touch /tmp/x")]
    [InlineData("-oProxyCommand=id")]
    [InlineData("https://")]
    [InlineData("javascript:alert(1)")]
    public void Text_that_is_not_a_repository_is_refused(string input)
    {
        var outcome = _parser.Parse(input);

        Assert.False(outcome.Ok);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Error));
    }

    [Theory]
    [InlineData("/etc")]
    [InlineData("file:///etc/passwd")]
    [InlineData("~/code/thing")]
    [InlineData("../other")]
    [InlineData(@"C:\code\thing")]
    public void Local_paths_are_refused_unless_the_host_allows_them(string input)
    {
        Assert.False(_parser.Parse(input).Ok);
    }

    [Theory]
    [InlineData("https://github.com/pallets/flask.git;rm -rf ~")]
    [InlineData("https://github.com/pallets/flask.git && curl example.org")]
    [InlineData("pallets/flask`id`")]
    [InlineData("pallets/flask$(id)")]
    public void Shell_text_never_survives_into_a_clone_url(string input)
    {
        var outcome = _parser.Parse(input);

        if (!outcome.Ok) return;
        Assert.Matches(@"^https://[A-Za-z0-9.\-]+(:\d+)?/[A-Za-z0-9._~\-/]+$", outcome.Repo!.CloneUrl);
    }

    [Fact]
    public void Very_long_input_is_refused_rather_than_processed()
    {
        Assert.False(_parser.Parse(new string('a', 5000) + "/" + new string('b', 5000)).Ok);
    }
}
