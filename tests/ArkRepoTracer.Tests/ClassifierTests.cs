using ArkRepoTracer.Analysis;

namespace ArkRepoTracer.Tests;

public class PathClassifierTests
{
    [Theory]
    [InlineData("src/app.py", FileKind.Code)]
    [InlineData("tests/test_app.py", FileKind.Test)]
    [InlineData("src/Shop.Tests/CartTests.cs", FileKind.Test)]
    [InlineData("web/src/__tests__/cart.test.ts", FileKind.Test)]
    [InlineData("docs/index.rst", FileKind.Docs)]
    [InlineData("README.md", FileKind.Docs)]
    [InlineData("node_modules/left-pad/index.js", FileKind.Generated)]
    [InlineData("wwwroot/lib/jquery/jquery.min.js", FileKind.Generated)]
    [InlineData("assets/logo.png", FileKind.Asset)]
    public void Files_are_sorted_by_what_they_are_for(string path, FileKind kind)
    {
        Assert.Equal(kind, PathClassifier.Kind(path));
    }

    [Theory]
    [InlineData("a/b/Program.cs", "C#")]
    [InlineData("main.go", "Go")]
    [InlineData("src/lib.rs", "Rust")]
    [InlineData("app.py", "Python")]
    [InlineData("index.tsx", "TypeScript")]
    public void Languages_are_read_from_the_extension(string path, string language)
    {
        Assert.Equal(language, PathClassifier.Language(path));
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("config/.env.production")]
    [InlineData("deploy/id_rsa")]
    [InlineData("certs/server.pfx")]
    [InlineData("infra/terraform.tfstate")]
    public void Credential_files_are_recognised_by_name(string path)
    {
        Assert.NotNull(PathClassifier.SensitiveKind(path));
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData(".env.sample")]
    [InlineData("src/environment.ts")]
    [InlineData("docs/keys.md")]
    public void Templates_and_lookalikes_are_not_credential_files(string path)
    {
        Assert.Null(PathClassifier.SensitiveKind(path));
    }

    [Theory]
    [InlineData("tests/test_apps/.env", true)]
    [InlineData("examples/tutorial/settings.py", true)]
    [InlineData("docs/config.rst", true)]
    [InlineData("src/settings.py", false)]
    [InlineData("deploy/prod.env", false)]
    public void Fixture_paths_are_told_from_real_ones(string path, bool fixture)
    {
        Assert.Equal(fixture, PathClassifier.IsFixturePath(path));
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("uv.lock")]
    [InlineData("sub/Cargo.lock")]
    public void Lockfiles_are_recognised(string path)
    {
        Assert.True(PathClassifier.IsLockfile(path));
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", "GitHub Actions")]
    [InlineData(".gitlab-ci.yml", "GitLab CI")]
    [InlineData("azure-pipelines.yml", "Azure Pipelines")]
    public void Ci_systems_are_recognised(string path, string system)
    {
        Assert.Equal(system, PathClassifier.CiSystem(path));
    }
}

public class CommitClassifierTests
{
    private static CommitInfo Classified(string subject, int bodyLength = 0, params string[] files)
    {
        var c = new CommitInfo
        {
            Sha = new string('a', 40),
            Subject = subject,
            BodyLength = bodyLength,
            Files = files.Select(f => new FileChange(f, 5, 1, false, null)).ToArray(),
            Added = 5 * files.Length,
            Deleted = files.Length,
        };
        CommitClassifier.Classify(c);
        return c;
    }

    [Theory]
    [InlineData("feat(cart): add coupons", "feat")]
    [InlineData("fix: null check on empty basket", "fix")]
    [InlineData("docs: explain the retry policy", "docs")]
    [InlineData("chore(deps): bump requests from 2.31 to 2.32", "deps")]
    [InlineData("refactor!: split the session store", "refactor")]
    public void Conventional_prefixes_decide_the_type(string subject, string type)
    {
        var c = Classified(subject);

        Assert.True(c.Conventional);
        Assert.Equal(type, c.Type);
    }

    [Theory]
    [InlineData("Fix crash when the basket is empty", "fix")]
    [InlineData("Bump werkzeug from 3.0.1 to 3.0.3", "deps")]
    [InlineData("Add tests for the coupon parser", "test")]
    [InlineData("Update the installation guide in the README", "docs")]
    public void Without_a_prefix_the_wording_decides(string subject, string type)
    {
        var c = Classified(subject);

        Assert.False(c.Conventional);
        Assert.Equal(type, c.Type);
    }

    [Theory]
    [InlineData("wip")]
    [InlineData("fix")]
    [InlineData("Update")]
    [InlineData("more changes")]
    [InlineData("stuff")]
    [InlineData("FIXED BUG")]
    public void Subjects_that_say_nothing_are_vague(string subject)
    {
        Assert.True(Classified(subject).Vague);
    }

    [Theory]
    [InlineData("Update CHANGES")]
    [InlineData("fix setup.py")]
    [InlineData("update docs/index.rst")]
    [InlineData("Fix crash when the basket is empty")]
    [InlineData("Add coupon support to the checkout")]
    public void Subjects_that_name_what_they_touched_are_not(string subject)
    {
        Assert.False(Classified(subject).Vague);
    }

    [Fact]
    public void A_careful_message_scores_higher_than_a_careless_one()
    {
        var careful = Classified("Fix crash when the basket is empty", bodyLength: 240);
        var careless = Classified("fix");

        Assert.True(careful.MessageScore >= 80, $"careful scored {careful.MessageScore}");
        Assert.True(careless.MessageScore <= 40, $"careless scored {careless.MessageScore}");
    }

    [Fact]
    public void A_merge_is_a_merge_and_is_not_scored()
    {
        var c = new CommitInfo { Sha = new string('b', 40), Subject = "Merge pull request #12 from someone/fix-typo", Parents = ["p1", "p2"] };
        CommitClassifier.Classify(c);

        Assert.Equal("merge", c.Type);
        Assert.False(c.Vague);
        Assert.Equal(-1, c.MessageScore);
    }
}
