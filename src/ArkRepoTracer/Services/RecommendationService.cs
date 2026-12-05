using System.Text.RegularExpressions;
using ArkRepoTracer.Analysis;
using ArkRepoTracer.Models;

namespace ArkRepoTracer.Services;

// =====================================================================================================================
//  RECOMMENDATIONS
//
//  Reads the finished report and the tree at HEAD, and writes what to do about what was found. One block per
//  recommendation: the condition that makes it apply, why, what to do, what only a person can do, and how to tell it
//  is done. FixPromptService turns each one into a prompt for an AI agent.
//
//  Three rules hold for every block:
//    - It applies only on evidence from this repository. No generic advice.
//    - "Why" carries numbers; anything read from the repository (paths, names, branch names) goes in Evidence,
//      which the prompt quotes as data, so a hostile file name cannot pass itself off as an instruction.
//    - A secret's value never appears. Findings are named by reference (S-001), rule, file and line.
// =====================================================================================================================

public sealed record RecommendationInputs(TraceReport Report, HeadSnapshot Head, RepoMeta? Meta, int Commits);

internal static class RecommendationSteps
{
    public static Recommendation See(this Recommendation r, IEnumerable<string> evidence) { r.Evidence.AddRange(evidence); return r; }
    public static Recommendation Do(this Recommendation r, params string[] steps) { r.Steps.AddRange(steps); return r; }
    public static Recommendation Person(this Recommendation r, params string[] steps) { r.HumanSteps.AddRange(steps); return r; }
    public static Recommendation Done(this Recommendation r, params string[] criteria) { r.DoneWhen.AddRange(criteria); return r; }
}

public sealed partial class RecommendationService
{
    /// <summary>The categories, in the order they are listed.</summary>
    public static readonly IReadOnlyList<(string Key, string Name)> Categories =
    [
        ("security", "Security"), ("cicd", "CI/CD"), ("testing", "Testing"), ("quality", "Code quality"), ("team", "Team"),
        ("ai", "AI governance"), ("release", "Releases"), ("visibility", "Visibility"), ("promotion", "Promotion and community"),
    ];

    public static string CategoryName(string key) => Categories.FirstOrDefault(c => c.Key == key).Name ?? key;

    // ---------- the files whose text is read ----------

    public const int MaxKeyFiles = 120;
    public const int MaxKeyFileChars = 200_000;

    /// <summary>The files whose contents the recommendations read: the README, CI definitions, Dockerfiles and a few settings files.</summary>
    public static bool ReadsFile(string path)
    {
        var name = PathClassifier.FileName(path);
        if (PathClassifier.CiSystem(path) is not null) return name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || name == "Jenkinsfile";
        if (IsDockerfile(path)) return true;
        if (!path.Contains('/')) return name.StartsWith("README", StringComparison.OrdinalIgnoreCase) || name is ".gitignore" or ".pre-commit-config.yaml";
        return path.Equals(".github/dependabot.yml", StringComparison.OrdinalIgnoreCase) || path.Equals(".github/dependabot.yaml", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(".github/README", StringComparison.OrdinalIgnoreCase) || path.StartsWith("docs/README", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDockerfile(string path)
    {
        var name = PathClassifier.FileName(path);
        return name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);
    }

    // ---------- what to look for inside CI definitions ----------

    private static readonly string[] TestCommands =
    [
        "dotnet test", "vstest", "npm test", "npm run test", "npm t ", "yarn test", "pnpm test", "pnpm run test", "bun test", "deno test", "jest", "vitest", "mocha",
        "karma", "playwright test", "cypress run", "nx test", "turbo run test", "turbo test", "pytest", "unittest", "tox", "nox", "go test", "cargo test", "nextest",
        "mvn", "gradle test", "gradlew test", "gradle build", "gradlew build", "gradle check", "gradlew check", "sbt test", "phpunit", "rspec", "rake test",
        "rake spec", "ctest", "make test", "make check", "swift test", "xcodebuild test", "flutter test", "dart test", "mix test", "bazel test", "zig build test",
    ];
    private static readonly string[] SecretScanners = ["gitleaks", "trufflehog", "detect-secrets", "ggshield", "gitguardian", "secretlint", "talisman", "git-secrets", "secret-detection"];
    private static readonly string[] CodeScanners =
    [
        "codeql", "semgrep", "sonar", "snyk", "trivy", "bandit", "gosec", "brakeman", "checkov", "tfsec", "grype", "osv-scanner", "dependency-review-action",
        "devskim", "spotbugs", "njsscan", "sast", "ossf/scorecard", "security-code-scan", "dependency-check",
    ];
    private static readonly string[] LintCommands =
    [
        "lint", "ruff", "flake8", "black --check", "prettier", "dotnet format", "golangci", "clippy", "rubocop", "checkstyle", "ktlint", "detekt", "biome",
        "fmt --check", "fmt -- --check", "gofmt", "mypy", "tsc --noemit", "pre-commit", "spotless", "phpcs", "shellcheck", "megalinter",
    ];
    private static readonly string[] CoverageTools = ["coverage", "codecov", "coveralls", "coverlet", "jacoco", "--cov", "lcov", "tarpaulin", "llvm-cov"];
    private static readonly string[] ReleaseTools =
    [
        "npm publish", "nuget push", "twine upload", "uv publish", "gh-action-pypi-publish", "cargo publish", "gh release", "action-gh-release", "release-please",
        "semantic-release", "goreleaser", "changesets", "mvn deploy", "gradle publish", "gem push", "release-drafter", "create-release",
    ];
    private static readonly string[] ImageBuilds = ["docker build", "build-push-action", "buildx", "compose build", "az acr build", "kaniko", "buildah", "podman build", "pack build"];
    private static readonly string[] UiLanguages = ["HTML", "Razor", "Vue", "Svelte", "Astro", "XAML", "Dart", "SCSS", "CSS"];

    [GeneratedRegex(@"^\s*-?\s*uses:\s*([\w.\-]+/[\w.\-/]+)@([^\s#]+)", RegexOptions.Multiline)]
    private static partial Regex ActionUse();
    [GeneratedRegex(@"^\s*permissions\s*:", RegexOptions.Multiline)]
    private static partial Regex PermissionsKey();
    [GeneratedRegex(@"ref:\s*\$\{\{\s*github\.(event\.pull_request\.head\.(sha|ref)|head_ref)")]
    private static partial Regex ChecksOutPullRequestHead();
    [GeneratedRegex(@"\$\{\{\s*github\.(head_ref|event\.(issue|pull_request|comment|review|review_comment|discussion|head_commit)[\w.]*\.(title|body|message|name|email|label|ref))\s*\}\}")]
    private static partial Regex UntrustedExpression();
    [GeneratedRegex(@"^(\s*)(-\s*)?run:\s*(.*)$")]
    private static partial Regex RunKey();
    [GeneratedRegex(@"^\s*(tags|release)\s*:|refs/tags/", RegexOptions.Multiline)]
    private static partial Regex TagTrigger();
    [GeneratedRegex(@"^\s*FROM\s+(?:--platform=\S+\s+)?(\S+)(?:\s+AS\s+(\S+))?", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex DockerFrom();
    [GeneratedRegex(@"^\s*USER\s+(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex DockerUser();
    [GeneratedRegex(@"^\s*ENV\s+\w*(PASSWORD|SECRET|TOKEN|APIKEY|API_KEY)\w*[=\s]+\S+", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex DockerSecretEnv();
    [GeneratedRegex(@"^\s{0,3}#{1,4}\s.*\b(install|installation|getting started|quick ?start|set ?up|usage|how to (run|use|build)|running|build|development|prerequisites|requirements)\b|^(install|installation|getting started|quick ?start|usage)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ReadmeHowTo();
    [GeneratedRegex(@"!\[[^\]]*\]\(([^)\s]+)[^)]*\)|<img[^>]+src=[""']([^""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex ReadmeImage();

    /// <summary>Everything the blocks below ask about, worked out once.</summary>
    private sealed class Facts
    {
        public readonly TraceReport R;
        public readonly HeadSnapshot Head;
        public readonly RepoMeta? Meta;
        public readonly int Commits;
        public readonly HashSet<string> Paths;
        public readonly List<(string Path, string Text)> Workflows, CiFiles, Dockerfiles;
        public readonly string CiText;
        public readonly (string Path, string Text)? Readme;
        public readonly string Branch;
        public readonly bool Solo, Team, Public, GitHub, HasCi, CiReadable, Dormant;
        public readonly int CodeFiles;
        public readonly double Kloc;

        public Facts(RecommendationInputs x)
        {
            R = x.Report;
            Head = x.Head;
            Meta = x.Meta;
            Commits = x.Commits;
            Paths = new HashSet<string>(Head.ByPath.Keys, StringComparer.OrdinalIgnoreCase);
            var texts = Head.KeyTexts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (Path: kv.Key, Text: kv.Value)).ToList();
            CiFiles = texts.Where(t => PathClassifier.CiSystem(t.Path) is not null).ToList();
            Workflows = CiFiles.Where(t => t.Path.StartsWith(".github/workflows/", StringComparison.Ordinal)).ToList();
            Dockerfiles = texts.Where(t => IsDockerfile(t.Path)).ToList();
            CiText = string.Join("\n", CiFiles.Select(t => t.Text)).ToLowerInvariant();
            var readmes = texts.Where(t => PathClassifier.FileName(t.Path).StartsWith("README", StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Path.Count(c => c == '/')).ToList();
            Readme = readmes.Count == 0 ? null : readmes[0];
            // A branch name is the repository's own text and is written inside instructions, so only plain characters are kept.
            var branch = new string(R.Repo.DefaultBranch.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '-').Take(80).ToArray());
            Branch = branch.Length == 0 ? "main" : branch;
            Solo = R.People.TotalPeople <= 1;
            Team = R.People.TotalPeople >= 3;
            Public = !R.Repo.IsPrivate;
            GitHub = R.Repo.Provider == "GitHub";
            HasCi = R.Reliability.Ci.Systems.Count > 0;
            CiReadable = CiFiles.Count > 0;
            Dormant = R.Activity.DaysSinceLastCommit > 365;
            CodeFiles = R.Code.FilesByKind.GetValueOrDefault(nameof(FileKind.Code));
            Kloc = (R.Code.LinesByKind.GetValueOrDefault(nameof(FileKind.Code)) + R.Code.LinesByKind.GetValueOrDefault(nameof(FileKind.Test))) / 1000.0;
        }

        public bool Has(params string[] paths) => paths.Any(Paths.Contains);
        public bool Check(string key) => R.Hygiene.Checklist.FirstOrDefault(c => c.Key == key) is { Present: true };
        public bool Listed(string key) => R.Hygiene.Checklist.Any(c => c.Key == key);
        public bool CiHas(string[] needles) => needles.Any(n => CiText.Contains(n, StringComparison.Ordinal));
        public string CiSystem => R.Reliability.Ci.Systems.FirstOrDefault() ?? (GitHub ? "GitHub Actions" : R.Repo.Provider == "GitLab" ? "GitLab CI" : "the host's CI");

        /// <summary>Build and test commands for the dependency ecosystems found, for the agent to verify and use.</summary>
        public string BuildAndTest()
        {
            var commands = new List<string>();
            foreach (var eco in R.Quality.Dependencies.Ecosystems)
                commands.Add(eco switch
                {
                    "NuGet" => "`dotnet restore`, `dotnet build --no-restore`, `dotnet test --no-build`",
                    "npm" => "`npm ci`, `npm run build` if the script exists, `npm test`",
                    "pip" or "Python" or "conda" => "install the dependencies, then `pytest`",
                    "Go modules" => "`go build ./...`, `go vet ./...`, `go test ./...`",
                    "Cargo" => "`cargo build --locked`, `cargo test --locked`",
                    "Maven" => "`mvn -B verify`",
                    "Gradle" => "`./gradlew build`",
                    "Bundler" => "`bundle install`, then the test task (`bundle exec rspec` or `bundle exec rake test`)",
                    "Composer" => "`composer install`, `vendor/bin/phpunit`",
                    "pub" => "`dart pub get` and `dart test` (or the `flutter` equivalents)",
                    "Hex" => "`mix deps.get`, `mix test`",
                    "SwiftPM" => "`swift build`, `swift test`",
                    "Deno" => "`deno test`",
                    _ => "",
                });
            var known = commands.Where(c => c.Length > 0).Distinct().ToList();
            return known.Count == 0 ? "the project's own build and test commands (find them in the README or the build files)" : string.Join("; ", known);
        }
    }

    public RecommendationSection Build(RecommendationInputs x)
    {
        var f = new Facts(x);
        var list = new List<Recommendation>();
        Recommendation Add(string key, string category, int priority, string effort, string title, string why)
        {
            var rec = new Recommendation { Key = key, Category = category, Priority = priority, Effort = effort, Title = title, Why = why };
            list.Add(rec);
            return rec;
        }

        Security(f, Add);
        Workflows(f, Add);
        Containers(f, Add);
        Delivery(f, Add);
        Testing(f, Add);
        Quality(f, Add);
        Team(f, Add);
        Ai(f, Add);
        Releases(f, Add);
        Visibility(f, Add);
        Promotion(f, Add);

        var order = Categories.Select((c, i) => (c.Key, i)).ToDictionary(c => c.Key, c => c.i);
        var items = list.Select((rec, i) => (rec, i)).OrderBy(t => t.rec.Priority).ThenBy(t => order.GetValueOrDefault(t.rec.Category, 99)).ThenBy(t => t.i).Select(t => t.rec).ToList();
        return new RecommendationSection
        {
            Items = items,
            ByCategory = Categories.Select(c => new BucketPoint(c.Key, items.Count(i => i.Category == c.Key))).Where(b => b.Count > 0).ToList(),
            Now = items.Count(i => i.Priority == 1),
            Next = items.Count(i => i.Priority == 2),
            Later = items.Count(i => i.Priority >= 3),
        };
    }

    private delegate Recommendation Adder(string key, string category, int priority, string effort, string title, string why);

    private static string S(int n) => n == 1 ? "" : "s";
    private static string IsAre(int n) => n == 1 ? "is" : "are";

    // =================================================================================================================
    //  SECURITY
    // =================================================================================================================

    private static void Security(Facts f, Adder add)
    {
        var s = f.R.Security;
        static string Where(SecretFinding x) => $"{x.Ref} {x.RuleName} at {x.File}:{x.Line} (added in {x.Sha})";

        var live = s.Secrets.Where(x => x.LiveAtHead && !x.InTestPath).ToList();
        if (live.Count > 0)
            add("sec-live-secrets", "security", 1, "M", "Revoke and rotate the credentials that are in the code",
                    $"{live.Count} credential{S(live.Count)} {IsAre(live.Count)} readable at HEAD by anyone who can read the repository.")
                .See(live.Take(15).Select(Where))
                .Do("For each finding, open the file at the line given and replace the hard-coded value with a lookup from the environment or the platform's secret store. Do not print, log or copy the value.",
                    "Add a committed example file (for instance `.env.example`) that names each setting with a placeholder, and make sure the real file's pattern is in `.gitignore`.",
                    "Make the application stop at start-up with a clear message when a required secret is missing.",
                    "Search the working tree for other copies of the same settings and move them out the same way.")
                .Person("Revoke each credential at its provider and issue a new one before anything else. Removing it from the code does not un-leak it.",
                    "Check the provider's access logs for use you do not recognise, starting at the date of the commit that added it.",
                    "Put the new values into the secret store the deployment reads from.")
                .Done("None of the findings is still in the tree.", "The application starts with its secrets supplied from outside the repository.", "A fresh trace reports no credentials at HEAD.");

        var buried = s.Secrets.Where(x => !x.LiveAtHead && !x.InTestPath).ToList();
        if (buried.Count > 0)
        {
            var serious = buried.Count(x => x.Severity is "critical" or "high");
            add("sec-buried-secrets", "security", serious > 0 ? 1 : 2, "M", "Rotate the credentials that were committed in the past",
                    $"{buried.Count} credential-shaped value{S(buried.Count)} {(buried.Count == 1 ? "was" : "were")} committed and later deleted ({serious} of high or critical severity). Every clone and fork still has {(buried.Count == 1 ? "it" : "them")}.")
                .See(buried.Take(15).Select(Where))
                .Do("Do not rewrite history. For each finding, look at the commit given and tell me what kind of credential it is and what it gives access to, without printing its value.",
                    "Check that current code and configuration no longer depend on any of them.",
                    "Only if I ask after rotating: prepare, but do not run, the `git filter-repo` command that would remove them from history, and list everyone and everything that would have to re-clone.")
                .Person("Rotate every one that was ever real. A later commit deleting it changed nothing for anyone who already cloned.",
                    "Decide whether purging history is worth a force-push. After rotation the old values are harmless, and purging breaks every clone, fork and open pull request.")
                .Done("Every finding is either rotated or confirmed to have been a placeholder.");
        }

        var files = s.SensitiveFiles.Where(x => x.AtHead && !x.InTestPath).ToList();
        if (files.Count > 0)
            add("sec-credential-files", "security", 1, "S", "Take credential files out of the repository",
                    $"{files.Count} file{S(files.Count)} that hold{(files.Count == 1 ? "s" : "")} secrets by nature {IsAre(files.Count)} tracked at HEAD.")
                .See(files.Take(15).Select(x => $"{x.Path} ({x.Kind})"))
                .Do("Stop tracking each file with `git rm --cached` so the local copy stays where it is.",
                    "Add a pattern for each to `.gitignore`.",
                    "Where the application needs the file to exist, commit an example beside it with placeholders and say in the README how to create the real one.")
                .Person("Treat what was in those files as leaked: rotate the keys, passwords and certificates they held.")
                .Done("`git ls-files` lists none of them.", "A new clone still builds and starts, following the README.");

        var found = s.Secrets.Count(x => !x.InTestPath);
        var preCommit = f.Head.KeyTexts.GetValueOrDefault(".pre-commit-config.yaml", "").ToLowerInvariant();
        if (!f.CiHas(SecretScanners) && !SecretScanners.Any(preCommit.Contains) && (found > 0 || f.CodeFiles >= 3))
            add("sec-secret-scanning", "security", found > 0 ? 2 : 3, "S", "Scan for credentials before they are committed",
                    found > 0
                        ? $"{found} credential-shaped value{S(found)} reached the history, and nothing in the repository would have stopped {(found == 1 ? "it" : "them")}: no secret scanner runs in CI or as a pre-commit hook."
                        : "No secret scanner runs in CI or as a pre-commit hook, so the first leaked credential will be found after it is public.")
                .Do("Add gitleaks as a pre-commit hook (`.pre-commit-config.yaml`), run with `--redact` so a finding never prints the value.",
                    $"Add a job to {f.CiSystem} that runs gitleaks on every pull request and fails it on a finding.",
                    "Add a `.gitleaks.toml` that allow-lists the test fixtures and documentation examples by path, not by value.")
                .Person(f.GitHub ? "In the repository settings, under Code security, turn on Secret scanning and Push protection." : "Turn on the host's own secret detection for the repository, if it has one.")
                .Done("A pull request that adds a token-shaped test string fails the scan.", "The scan passes on the current tree.");

        if (!s.HasSecurityPolicy && (f.Public || !f.Solo))
            add("sec-policy", "security", 3, "S", "Add a security policy",
                    "There is no SECURITY.md, so someone who finds a vulnerability has no private way to report it.")
                .Do("Add `SECURITY.md` at the root: which versions get fixes, how to report a vulnerability privately, and how soon to expect an answer.",
                    "Link it from the README.")
                .Person(f.GitHub ? "Turn on Private vulnerability reporting in the repository settings, and give me the contact address to put in the file." : "Give me the contact address to put in the file.")
                .Done("`SECURITY.md` exists and names a private channel that works.");

        var deps = f.R.Quality.Dependencies;
        if (deps.Manifests > 0 && !s.HasDependencyBot)
            add("sec-dependency-updates", "security", 2, "S", "Turn on automated dependency updates",
                    $"{deps.Manifests} dependency manifest{S(deps.Manifests)} and no Dependabot or Renovate configuration. Known-vulnerable dependencies are the most common way in.")
                .See(deps.Ecosystems.Select(e => "ecosystem: " + e))
                .Do(f.GitHub
                        ? "Add `.github/dependabot.yml` with one entry for each ecosystem listed, on a weekly schedule, grouping minor and patch updates so they arrive as one pull request."
                        : "Add a `renovate.json` covering each ecosystem listed, grouping minor and patch updates.",
                    f.Workflows.Count > 0 ? "Add the `github-actions` ecosystem too, so the workflows' actions are kept current." : "Cover the CI definitions too, if the tool supports them.")
                .Person(f.GitHub ? "Turn on Dependabot alerts and Dependabot security updates in the repository settings." : "Install the Renovate app, or schedule it in CI.")
                .Done("The configuration is valid and the first update pull requests open.");
        else if (f.Workflows.Count > 0 && f.Head.KeyTexts.Where(kv => kv.Key.StartsWith(".github/dependabot", StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Value).FirstOrDefault() is { } bot &&
                 !bot.Contains("github-actions", StringComparison.OrdinalIgnoreCase))
            add("sec-dependabot-actions", "security", 3, "S", "Let Dependabot update the workflow actions too",
                    $"Dependabot is configured, but not for the `github-actions` ecosystem, and there {IsAre(f.Workflows.Count)} {f.Workflows.Count} workflow{S(f.Workflows.Count)}.")
                .Do("Add a `github-actions` entry with `directory: \"/\"` to `.github/dependabot.yml`, on the same schedule as the others.")
                .Done("Dependabot opens pull requests for outdated actions.");

        if (f.Listed("lockfile") && !f.Check("lockfile"))
            add("sec-lockfile", "security", 2, "S", "Commit a dependency lockfile",
                    "Dependencies are declared without a lockfile, so each install can resolve to different versions from the ones that were tested.")
                .See(deps.Ecosystems.Select(e => "ecosystem: " + e))
                .Do("Generate the lockfile with the package manager the project already uses, and commit it.",
                    "Make CI install from the lockfile only (`npm ci`, `cargo build --locked`, `uv sync --frozen` and the like).",
                    "Check that `.gitignore` does not exclude the lockfile.")
                .Done("The lockfile is tracked, and CI fails if it is out of step with the manifest.");

        if (f.HasCi && f.CiReadable && f.CodeFiles >= 10 && !f.CiHas(CodeScanners))
            add("sec-code-scanning", "security", 2, "S", "Add static security analysis to CI",
                    $"{f.CodeFiles:N0} source files and no code scanner in the pipeline (CodeQL, Semgrep, Sonar, Snyk, Trivy or similar).")
                .See(f.R.Code.Languages.Where(l => PathClassifier.IsProgrammingLanguage(l.Name)).Take(5).Select(l => "language: " + l.Name))
                .Do(f.GitHub
                        ? "Add a CodeQL workflow (`github/codeql-action`) for the languages listed, on pull requests and on a weekly schedule."
                        : $"Add a Semgrep job to {f.CiSystem} with the default rule set for the languages listed, on every merge request.",
                    "Run it once and list what it reports by severity. Fix what is clearly real; do not silence findings to make it pass.")
                .Person(f.GitHub ? "Review the first results under Security, Code scanning." : "Decide which severities should fail the pipeline.")
                .Done("The scanner runs on every pull request and its results are visible.");

        if (s.SignedPct < 5 && f.R.People.TotalPeople >= 2 && f.Commits >= 50)
            add("sec-signed-commits", "security", 3, "S", "Sign commits",
                    $"{s.SignedPct:0.#}% of commits are signed, so an author name on a commit proves nothing about who made it.")
                .Do("Add a short section to the contributing guide on signing with an SSH key: `git config gpg.format ssh`, `git config user.signingkey <path to public key>`, `git config commit.gpgsign true`.")
                .Person("Each contributor adds their signing key to their account on the host.", $"Once everyone signs, require signed commits on `{f.Branch}` with a branch rule.")
                .Done("New commits show as verified on the host.");

        var q = f.R.Quality;
        if (!f.Solo && f.Team && q.PullRequestPct < 20 && f.Commits >= 50)
            add("sec-review-gate", "security", 2, "S", "Land changes through reviewed pull requests",
                    $"Only {q.PullRequestPct:0}% of what landed on the default branch came through a pull or merge request. The rest has no review trail.")
                .See([$"default branch: {f.Branch}"])
                .Do("Add a pull request template that asks what changed, why, and how it was tested.",
                    "If there is no CODEOWNERS file, propose one from the directory ownership in this report, and ask me for the handles.")
                .Person("Protect the default branch: require a pull request, at least one approval, passing checks, and no force-pushes.")
                .Done("A direct push to the default branch is refused.", "New commits on it carry a pull request number.");

        if (f.Team && !f.Check("codeowners"))
        {
            var owners = f.R.Code.Directories.Where(d => d.Owner.Length > 0 && d.Path != "(root)" && d.Commits >= 5).Take(8).ToList();
            if (owners.Count > 0)
                add("sec-codeowners", "security", 3, "S", "Add a CODEOWNERS file",
                        $"{f.R.People.TotalPeople:N0} people have committed and no file says who reviews what.")
                    .See(owners.Select(d => $"{d.Path}/ is mostly changed by {d.Owner} ({d.OwnerPct:0}% of changes)"))
                    .Do($"Create `{(f.GitHub ? ".github/CODEOWNERS" : "CODEOWNERS")}` with one line per directory listed, and a default owner on the first line.",
                        "Ask me for each person's handle on the host. Do not guess a handle from a name.",
                        "Where one person owns a directory alone, ask me who the second owner should be.")
                    .Person("Require review from code owners in the branch rule.")
                    .Done("The file is valid on the host and a pull request requests its owners automatically.");
        }
    }

    // =================================================================================================================
    //  GITHUB ACTIONS WORKFLOWS (security of the pipeline itself)
    // =================================================================================================================

    private static void Workflows(Facts f, Adder add)
    {
        if (f.Workflows.Count == 0) return;

        var unpinned = new List<string>();
        var total = 0;
        foreach (var (path, text) in f.Workflows)
            foreach (Match m in ActionUse().Matches(text))
            {
                var owner = m.Groups[1].Value.Split('/')[0];
                if (owner is "actions" or "github" || m.Groups[2].Value.Length == 40 && m.Groups[2].Value.All(Uri.IsHexDigit)) continue;
                total++;
                var line = $"{m.Groups[1].Value}@{m.Groups[2].Value} in {path}";
                if (!unpinned.Contains(line)) unpinned.Add(line);
            }
        if (total > 0)
            add("sec-actions-pinning", "security", 2, "S", "Pin third-party actions to a commit",
                    $"{total} use{S(total)} of a third-party action by tag or branch. A tag can be moved to different code after you reviewed it, and that code runs with the workflow's token and secrets.")
                .See(unpinned.Take(12))
                .Do("For each action listed, replace the tag with the full commit SHA that the tag points to today, and keep the tag in a trailing comment (`uses: owner/action@<sha> # v4.1.0`).",
                    "Look the SHA up from the action's own repository. Do not invent one.",
                    "Make sure Dependabot or Renovate covers `github-actions`, so the pins keep moving.")
                .Done("No third-party `uses:` line ends in a tag or a branch name.", "The workflows still pass.");

        var open = f.Workflows.Where(w => !PermissionsKey().IsMatch(w.Text)).Select(w => w.Path).ToList();
        if (open.Count > 0)
            add("sec-workflow-permissions", "security", 2, "S", "Give workflows the least permission they need",
                    $"{open.Count} workflow{S(open.Count)} {(open.Count == 1 ? "sets" : "set")} no `permissions:`, so the job token takes whatever the repository default allows, which is often write access.")
                .See(open.Take(12))
                .Do("Add `permissions: contents: read` at the top of each workflow listed.",
                    "Where a job needs more (releases, packages, pull request comments, OIDC), grant exactly that on the job, not on the workflow.")
                .Person("Set the default workflow permissions to read-only in the repository's Actions settings.")
                .Done("Every workflow declares its permissions.", "The workflows still pass.");

        var risky = f.Workflows.Where(w => w.Text.Contains("pull_request_target", StringComparison.Ordinal) && ChecksOutPullRequestHead().IsMatch(w.Text)).Select(w => w.Path).ToList();
        if (risky.Count > 0)
            add("sec-pull-request-target", "security", 1, "M", "Stop running pull request code with repository secrets",
                    $"{risky.Count} workflow{S(risky.Count)} run{(risky.Count == 1 ? "s" : "")} on `pull_request_target` and check{(risky.Count == 1 ? "s" : "")} out the pull request's own code. Anyone who can open a pull request can then run code with the repository's write token and secrets.")
                .See(risky)
                .Do("Change the trigger to `pull_request` wherever the job only builds and tests.",
                    "Where write access is really needed (labelling, commenting), split the work: an unprivileged `pull_request` job that builds and uploads a result, and a `workflow_run` job that reads the result and never checks out or executes the pull request's code.",
                    "Remove every checkout of `github.event.pull_request.head` from a `pull_request_target` job.")
                .Person("Rotate any secret those workflows could read, if the repository accepts pull requests from forks.")
                .Done("No `pull_request_target` job checks out or runs code from the pull request.");

        var injected = new List<string>();
        foreach (var (path, text) in f.Workflows)
        {
            var runIndent = -1;
            var hits = 0;
            foreach (var raw in text.Split('\n'))
            {
                var indent = raw.Length - raw.TrimStart().Length;
                var run = RunKey().Match(raw);
                if (run.Success)
                {
                    var rest = run.Groups[3].Value.Trim();
                    runIndent = rest.Length == 0 || rest[0] is '|' or '>' ? run.Groups[1].Length + run.Groups[2].Length : -1;
                    if (runIndent < 0 && UntrustedExpression().IsMatch(rest)) hits++;
                    continue;
                }
                if (runIndent < 0) continue;
                if (raw.Trim().Length > 0 && indent <= runIndent) { runIndent = -1; continue; }
                if (UntrustedExpression().IsMatch(raw)) hits++;
            }
            if (hits > 0) injected.Add($"{path} ({hits} place{S(hits)})");
        }
        if (injected.Count > 0)
            add("sec-workflow-injection", "security", 2, "S", "Keep untrusted text out of workflow scripts",
                    "Workflow scripts expand text that an outsider controls (a pull request title, a branch name, a commit message) straight into the shell. A crafted title becomes a command.")
                .See(injected.Take(12))
                .Do("In each place, move the `${{ ... }}` expression into the step's `env:` block and use the environment variable, quoted, in the script.",
                    "Leave expressions that only appear in `if:` or `with:` as they are.")
                .Done("No `run:` script contains an expression that reads a title, body, message, name or branch from the event.");

        if (!f.Workflows.Any(w => w.Text.Contains("pull_request", StringComparison.Ordinal) || w.Text.Contains("merge_group", StringComparison.Ordinal)))
            add("ci-no-pr-trigger", "cicd", 2, "S", "Run CI on pull requests",
                    "No workflow runs on `pull_request`, so a change is only checked after it has landed.")
                .See(f.Workflows.Take(8).Select(w => w.Path))
                .Do("Add `pull_request:` to the triggers of the workflow that builds and tests.",
                    "Add `concurrency` with `cancel-in-progress: true`, keyed on the pull request, so a new push replaces the run before it.")
                .Person("Make that check required on the default branch.")
                .Done("Opening a pull request starts the build, and a failing test blocks the merge.");
    }

    // =================================================================================================================
    //  CONTAINERS
    // =================================================================================================================

    private static void Containers(Facts f, Adder add)
    {
        if (f.Dockerfiles.Count == 0) return;
        var findings = new List<string>();
        foreach (var (path, text) in f.Dockerfiles.Take(10))
        {
            var stages = DockerFrom().Matches(text).Select(m => m.Groups[2].Value).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in DockerFrom().Matches(text))
            {
                var image = m.Groups[1].Value;
                if (image.Equals("scratch", StringComparison.OrdinalIgnoreCase) || image.Contains('$') || stages.Contains(image) || image.Contains('@')) continue;
                var name = image[(image.LastIndexOf('/') + 1)..];
                if (!name.Contains(':') || name.EndsWith(":latest", StringComparison.OrdinalIgnoreCase))
                    findings.Add($"{path}: base image {image} is not pinned to a version");
            }
            var users = DockerUser().Matches(text);
            if (users.Count == 0 || users[^1].Groups[1].Value is "root" or "0" or "0:0")
                findings.Add($"{path}: the container runs as root (no USER for the final stage)");
            if (DockerSecretEnv().IsMatch(text))
                findings.Add($"{path}: an ENV line gives a value to a variable named like a secret");
            var dir = path.Contains('/') ? path[..(path.LastIndexOf('/') + 1)] : "";
            if (!f.Has(dir + ".dockerignore", ".dockerignore"))
                findings.Add($"{path}: no .dockerignore, so the whole folder (including .git and local settings) is sent to the build");
        }
        if (findings.Count > 0)
            add("sec-dockerfile", "security", findings.Any(x => x.Contains("named like a secret")) ? 2 : 3, "S", "Harden the container images",
                    $"{findings.Count} thing{S(findings.Count)} in the Dockerfile{S(f.Dockerfiles.Count)} make the image less safe or less repeatable than it could be.")
                .See(findings.Take(14))
                .Do("Pin each base image to a specific version tag (and a digest where the registry gives one).",
                    "Create an unprivileged user and switch to it with `USER` before the final `ENTRYPOINT` or `CMD`. Check that the application can still write where it must.",
                    "Remove secret values from `ENV`. Pass them at run time, or with `RUN --mount=type=secret` when the build itself needs one.",
                    "Add a `.dockerignore` that leaves out `.git`, local settings, build output, tests and documentation.")
                .Done("The image builds, starts, and reports a non-root user (`docker run --rm <image> id`).");

        if (f.HasCi && f.CiReadable && !f.CiHas(ImageBuilds))
            add("ci-docker", "cicd", 3, "S", "Build the container image in CI",
                    "There is a Dockerfile, and nothing in the pipeline builds it, so a broken image is found at deployment.")
                .See(f.Dockerfiles.Take(5).Select(d => d.Path))
                .Do($"Add a job to {f.CiSystem} that builds each Dockerfile on every pull request, without pushing.",
                    "Use the build cache the CI system offers so the job stays quick.")
                .Done("A pull request that breaks the Dockerfile fails CI.");
    }

    // =================================================================================================================
    //  CI/CD
    // =================================================================================================================

    private static void Delivery(Facts f, Adder add)
    {
        var ci = f.R.Reliability.Ci;
        var tests = f.R.Quality.Tests;

        if (!f.HasCi && f.CodeFiles >= 3)
            add("ci-none", "cicd", 1, "M", "Set up continuous integration",
                    $"{f.CodeFiles:N0} source files and no CI configuration. Nothing checks that the default branch still builds.")
                .See(f.R.Quality.Dependencies.Ecosystems.Select(e => "ecosystem: " + e).Append($"default branch: {f.Branch}"))
                .Do($"Add a {f.CiSystem} definition that runs on every pull request and on pushes to the default branch.",
                    $"Have it run: {f.BuildAndTest()}. Run the same commands locally first and use the ones that actually work.",
                    "Cache dependencies, give the job read-only permissions, and cancel a run when a newer push replaces it.",
                    "Add the pipeline's status badge to the top of the README.")
                .Person("Make the check required before merging into the default branch.")
                .Done("The pipeline passes on the current tree.", "A pull request with a deliberately broken test fails it.");

        if (f.HasCi && f.CiReadable && tests.TestFiles > 0 && !f.CiHas(TestCommands))
            add("ci-no-tests", "cicd", 2, "S", "Run the tests in CI",
                    $"There {IsAre(tests.TestFiles)} {tests.TestFiles:N0} test file{S(tests.TestFiles)}, and no test command in the CI definitions.")
                .See(f.CiFiles.Take(8).Select(c => c.Path))
                .Do($"Add a step that runs the tests: {f.BuildAndTest()}.",
                    "If the tests are run by a script or a make target the trace could not see through, tell me which, and change nothing.")
                .Done("The pipeline's log shows the tests running, and a failing test fails the pipeline.");

        if (ci.RunsAvailable && ci.SuccessPct < 85)
            add("ci-flaky", "cicd", ci.SuccessPct < 70 ? 1 : 2, "M", "Stabilise the pipeline",
                    $"{ci.SuccessPct:0}% of the last {ci.Runs} runs passed. A pipeline that fails this often is ignored, and then it protects nothing.")
                .See(ci.Workflows.Where(w => w.SuccessPct < 85).Take(8).Select(w => $"{w.Name}: {w.SuccessPct:0}% of {w.Runs} runs passed"))
                .Do(f.GitHub
                        ? "For each workflow listed, read the recent failures (`gh run list --workflow <name> --status failure --limit 20`, then `gh run view <id> --log-failed`)."
                        : "For each pipeline listed, read the logs of the recent failed runs.",
                    "Sort the failures into: a test that sometimes fails, a problem outside the code (network, runner, rate limit), and a real defect.",
                    "Fix the tests that sometimes fail. If one cannot be fixed now, quarantine it with a link to an issue; do not delete it.",
                    "Add a retry only around steps that reach the network.")
                .Done("Twenty runs in a row on the default branch pass.");

        if (ci.MedianMinutes is > 15)
            add("ci-slow", "cicd", 3, "M", "Make the pipeline faster",
                    $"A typical run takes {ci.MedianMinutes:0} minutes. Past ten, people stop waiting for it and start batching changes.")
                .Do("Measure which jobs and steps take the time before changing anything, and tell me.",
                    "Cache dependencies and build output, split independent jobs to run side by side, and skip jobs when only documentation changed.",
                    "Cancel a run when a newer push to the same pull request replaces it.")
                .Done("The median run is under ten minutes, with the same checks.");

        if (f.HasCi && f.CiReadable && f.Check("lint") && !f.CiHas(LintCommands))
            add("ci-lint", "cicd", 3, "S", "Check formatting and lint in CI",
                    "A formatter or linter is configured, and the pipeline does not run it, so the configuration is advice.")
                .See(f.R.Hygiene.Checklist.Where(c => c.Key == "lint").Select(c => c.Detail))
                .Do("Add a step that runs the configured tool in check mode and fails on a difference.",
                    "Fix or format the existing violations in one commit of their own, with no other change in it.")
                .Done("A badly formatted change fails the pipeline.");

        if (f.HasCi && f.CiReadable && tests.TestFiles > 0 && f.CiHas(TestCommands) && !f.CiHas(CoverageTools))
            add("ci-coverage", "cicd", 3, "S", "Measure test coverage in CI",
                    "Tests run in the pipeline, and nothing records how much of the code they reach. The trace can only count test files, which is not coverage.")
                .Do("Turn on the test runner's coverage output and publish the summary with each run.",
                    "Do not set a threshold yet. Record the figure first.")
                .Person("Once there is a baseline, decide the floor that a pull request must not go below.")
                .Done("Every run shows a coverage figure.");
    }

    // =================================================================================================================
    //  TESTING
    // =================================================================================================================

    private static void Testing(Facts f, Adder add)
    {
        var t = f.R.Quality.Tests;
        if (f.CodeFiles < 3) return;
        var start = f.R.Reliability.FixMagnets.Take(5).Select(m => $"{m.Path} ({m.FixCommits} fixes in {m.Commits} commits)")
            .Concat(f.R.Code.Hotspots.Take(5).Select(h => $"{h.Path} (changed {h.Commits} times, {h.Lines:N0} lines)")).Take(8).ToList();

        if (t.TestFiles == 0)
            add("test-none", "testing", 1, "L", "Start a test suite",
                    $"{f.CodeFiles:N0} source files and not one test file.")
                .See(start)
                .Do("Set up the test framework that is usual for the main language, with one command that runs everything.",
                    "Begin with the files listed: they break or change the most. Write tests that pin down what the code does today, before changing any of it.",
                    "Do not change production code to make a test pass. If a test shows a defect, report it and leave the test failing or marked as an expected failure.",
                    "Wire the test command into CI.")
                .Done("One command runs the suite and it passes.", "Each file listed has at least one test that would fail if its main behaviour changed.");
        else if (t.TestLinePct < 5 || t.CodeCommitsWithTestsPct < 10)
            add("test-thin", "testing", 2, "L", "Grow the tests where the code breaks",
                    $"Tests are {t.TestLinePct:0.#}% of the code, and {t.CodeCommitsWithTestsPct:0}% of code changes also change a test.")
                .See(start)
                .Do("For each file listed, read its recent fix commits and write a test for each defect that was fixed.",
                    "Then cover the main paths of each file with tests that pin down today's behaviour.",
                    "Keep each test small and named for the behaviour it protects.")
                .Done("Every file listed has tests that fail when its behaviour changes.", "The suite still passes with one command.");

        if (t.SkippedAtHead > 10)
            add("test-skipped", "testing", t.SkippedAtHead > 50 ? 2 : 3, "M", "Fix or delete the skipped tests",
                    $"{t.SkippedAtHead:N0} tests are skipped or disabled. A skipped test protects nothing and hides that it does not.")
                .See(t.SkippedFiles.Select(x => $"{x.Path} ({x.Count} skipped)"))
                .Do("For each skipped test, run it and find out why it was skipped.",
                    "Fix it if the test is right, delete it if what it tested is gone, and if it must stay skipped give the reason and an issue link in the skip itself.")
                .Done("Every remaining skip states its reason.");
    }

    // =================================================================================================================
    //  CODE QUALITY
    // =================================================================================================================

    private static void Quality(Facts f, Adder add)
    {
        var r = f.R;
        var q = r.Quality;

        var conflicted = f.Head.Files.Where(x => x.ConflictMarkers > 0).Select(x => x.Path).ToList();
        if (conflicted.Count > 0)
            add("qual-conflict-markers", "quality", 1, "S", "Resolve the merge conflicts left in the code",
                    $"{conflicted.Count} file{S(conflicted.Count)} at HEAD still contain{(conflicted.Count == 1 ? "s" : "")} merge conflict markers. Those files are broken right now.")
                .See(conflicted.Take(12))
                .Do("Open each file, read both sides of each conflict and the commits they came from, and keep what was meant.",
                    "If it is not clear which side is right, stop and ask me.",
                    "Add a CI check that fails when a line starts with `<<<<<<<` or `>>>>>>>`.")
                .Done("No conflict marker is left, and the project builds and its tests pass.");

        if (!f.Check("gitignore"))
            add("qual-gitignore", "quality", 2, "S", "Add a .gitignore",
                    "There is no `.gitignore` at the root, so build output and local settings are one `git add .` from being committed.")
                .Do("Add a `.gitignore` for the languages and tools the repository uses, including `.env` files, editor folders and build output.")
                .Done("After a full build, `git status` shows nothing untracked that should not be committed.");

        if (r.Hygiene.JunkFiles > 0)
            add("qual-junk", "quality", r.Hygiene.JunkFiles > 50 ? 2 : 3, "S", "Remove files that should never have been committed",
                    $"{r.Hygiene.JunkFiles:N0} tracked file{S(r.Hygiene.JunkFiles)} {IsAre(r.Hygiene.JunkFiles)} build output, editor state or operating-system litter.")
                .See(r.Hygiene.JunkKinds.Select(k => $"{k.Path}: {k.Count} file{S(k.Count)}").Concat(r.Hygiene.JunkExamples.Take(6)))
                .Do("Stop tracking them with `git rm -r --cached`, leaving the local copies alone.",
                    "Add a `.gitignore` pattern for each kind.",
                    "Do it in one commit that changes nothing else.")
                .Done("`git ls-files` lists none of them, and the project still builds from a new clone.");

        var hot = r.Code.Hotspots.Where(h => h.Score >= 60 && h.Lines >= 400).Take(5).ToList();
        if (hot.Count > 0)
            add("qual-hotspots", "quality", 2, "L", "Break up the hotspots",
                    $"{hot.Count} file{S(hot.Count)} {IsAre(hot.Count)} both large and changed constantly. That is where defects and effort pile up.")
                .See(hot.Select(h => $"{h.Path} ({h.Lines:N0} lines, {h.Commits} commits, {h.FixCommits} fixes, {h.Authors} authors)"))
                .Do("Take one file at a time, the first one first.",
                    "Before touching it, make sure tests pin down its behaviour; write them if they are missing.",
                    "Find the separate responsibilities in it and move each into its own unit, one small commit per move, with no change in behaviour.",
                    "Run the tests after every move.")
                .Done("Each file listed is smaller, its tests pass unchanged, and no public behaviour changed.");

        if (r.Reliability.FixMagnets.Count >= 3)
            add("qual-fix-magnets", "quality", 2, "M", "Stop the same files breaking again",
                    $"{r.Reliability.FixMagnets.Count} files attract fix after fix.")
                .See(r.Reliability.FixMagnets.Take(8).Select(m => $"{m.Path} ({m.FixCommits} of its {m.Commits} commits are fixes)"))
                .Do("For each file, read its fix commits (`git log --follow -p -- <path>`) and say what kind of defect keeps coming back.",
                    "Write a test for each recurring kind.",
                    "Where the cause is the design (unclear state, missing validation, a function doing too much), propose the change and wait for my answer before making it.")
                .Done("Each file listed has tests for the defects that recurred.");

        if (r.Code.LargestFiles.FirstOrDefault() is { Lines: > 3000 })
            add("qual-large-file", "quality", 3, "L", "Split the largest source files",
                    "The largest source file is over 3,000 lines. Nobody can hold a file that size in their head.")
                .See(r.Code.LargestFiles.Where(x => x.Lines > 1500).Take(6).Select(x => $"{x.Path} ({x.Lines:N0} lines)"))
                .Do("For each file, list the groups of functions or types that belong together and propose where each group should live.",
                    "Move one group at a time, with tests passing after each move and no change in behaviour.")
                .Done("No source file is over 1,500 lines, or you have told me why one must be.");

        if (q.Debt.PerKloc > 5 && q.Debt.Total >= 20)
            add("qual-debt", "quality", 3, "M", "Work through the TODO and FIXME markers",
                    $"{q.Debt.Total:N0} TODO, FIXME and HACK markers at HEAD, {q.Debt.PerKloc:0.#} for every 1,000 lines. They are debt nobody has scheduled.")
                .See(q.Debt.TopFiles.Take(8).Select(x => $"{x.Path} ({x.Count})"))
                .Do("Go through the markers in the files listed, oldest first (`git blame` gives the age).",
                    "Do the ones that take a few minutes. Delete the ones that no longer apply.",
                    "For the rest, write one line each for an issue and replace the marker's text with the issue reference once I have filed them.")
                .Done("Every marker left in those files points at an issue.");

        var silenced = f.Kloc <= 0 ? 0 : q.Suppressions.AtHead / f.Kloc;
        if (q.Suppressions.AtHead >= 20 && silenced > 3)
            add("qual-suppressions", "quality", 3, "M", "Fix the warnings that are being silenced",
                    $"{q.Suppressions.AtHead:N0} warnings are switched off in the code itself, {silenced:0.#} for every 1,000 lines.")
                .See(q.Suppressions.TopFiles.Take(8).Select(x => $"{x.Path} ({x.Count})"))
                .Do("For each suppression in the files listed, remove it and read the warning it was hiding.",
                    "Fix the cause where that is a small change. Where it is not, put the suppression back with a comment saying why.")
                .Done("Every suppression left carries a reason.");

        var cross = r.Code.Coupling.Where(c => c.CrossModule).ToList();
        if (cross.Count >= 5)
            add("qual-coupling", "quality", 3, "L", "Untangle modules that always change together",
                    $"{cross.Count} pairs of files in different modules keep changing in the same commit. They share an idea the design does not name.")
                .See(cross.Take(8).Select(c => $"{c.A} and {c.B} ({c.Shared} commits together)"))
                .Do("For each pair, say what the two files both know that makes them change together.",
                    "Propose where that knowledge should live once (a shared type, one module owning the rule, an interface). Wait for my answer before moving code.")
                .Done("You have given me a proposal for each pair, and made the ones I approved.");

        if (r.Reliability.RevertPct > 3 && r.Reliability.Reverts >= 5)
            add("qual-reverts", "quality", 2, "M", "Find out why changes keep being reverted",
                    $"{r.Reliability.RevertPct:0.#}% of commits are reverts ({r.Reliability.Reverts:N0}).")
                .See(r.Reliability.RevertList.Take(8).Select(x => $"{x.Sha} reverted {x.RevertedSha ?? "an earlier commit"}"))
                .Do("For each revert listed, read the reverted commit and say why it had to come out: no test, a test that did not catch it, a missed review, a deployment problem.",
                    "Tell me the two or three causes that repeat, and what check would have caught each.")
                .Done("You have reported the repeating causes and a check for each.");

        if (q.Dependencies.Manifests > 0 && q.Dependencies.DaysSinceLastUpdate is > 365)
            add("qual-deps-stale", "quality", 2, "M", "Bring the dependencies up to date",
                    $"No dependency file has changed for {q.Dependencies.DaysSinceLastUpdate:N0} days.")
                .See(q.Dependencies.Ecosystems.Select(e => "ecosystem: " + e))
                .Do("List the outdated dependencies and the known vulnerabilities with the package manager's own audit command.",
                    "Apply patch and minor updates first, in one commit, and run the tests.",
                    "Take major updates one at a time, reading each one's migration notes. Stop and ask when an update needs a code change you are not sure of.")
                .Done("The audit reports no known vulnerability of high severity, and the tests pass.");

        if (!f.Check("lint") && f.CodeFiles >= 3)
            add("qual-lint", "quality", 3, "S", "Agree a formatter and a linter",
                    "No formatter or linter configuration was found at the root. Style is then argued in review, one change at a time.")
                .Do("Add an `.editorconfig`, and the formatter and linter that are usual for the main language, with their default rules.",
                    "Format the whole tree in one commit that changes nothing else, and add that commit's hash to `.git-blame-ignore-revs`.")
                .Done("One command checks formatting and lint, and it passes.");

        if (q.Sizes.GiantPct > 5)
            add("qual-giant-commits", "quality", 3, "S", "Keep changes small enough to review",
                    $"{q.Sizes.GiantPct:0.#}% of commits change over 2,000 lines or 100 files. A change that size cannot be reviewed or bisected.")
                .Do("Add to the contributing guide: one purpose for each pull request, and generated or reformatted files in a commit of their own.",
                    "Add a pull request template with a line for what the change does and how it was tested.")
                .Person("Agree a size above which a pull request is sent back to be split.")
                .Done("The guide and the template are in the repository.");

        var m = q.Messages;
        if (m.AverageScore > 0 && (m.AverageScore < 65 || m.VaguePct > 15))
            add("qual-commit-messages", "quality", 3, "S", "Write commit messages that say why",
                    $"Commit messages score {m.AverageScore}/100, and {m.VaguePct:0}% say almost nothing (\"fix\", \"update\", \"wip\").")
                .Do("Add a commit message template (`.gitmessage`): a subject under 72 characters that says what changed, a body that says why, and the issue it belongs to.",
                    "Say in the contributing guide how to turn it on (`git config commit.template .gitmessage`).",
                    "Add a commit-message check to CI or as a hook, with the rules the team already mostly follows.")
                .Done("The template is in the repository and a message that is only \"fix\" is refused.");

        if (r.Code.DeadWeightBytes > 50L * 1024 * 1024)
            add("qual-dead-weight", "quality", 3, "M", "Decide what to do about large files that only history carries",
                    $"{r.Code.DeadWeightBytes / (1024 * 1024):N0} MB of large files are gone from HEAD and still downloaded by every clone.")
                .See(r.Code.BiggestBlobs.Where(b => !b.AtHead).Take(8).Select(b => $"{b.Path} ({b.Bytes / (1024 * 1024.0):0.#} MB)"))
                .Do("Do not rewrite history. List the files, what they were, and whether anything still needs them.",
                    "Make sure the same kind of file cannot come back: a `.gitignore` pattern, or Git LFS for the ones that belong in the repository.")
                .Person("Decide whether a history rewrite is worth it. It shrinks every future clone and breaks every existing one.")
                .Done("New large binaries are ignored or go to LFS.");

        var branches = r.Hygiene.Branches;
        if (branches.Stale > 10)
            add("qual-stale-branches", "quality", 3, "S", "Clear out old branches",
                    $"{branches.Stale} branches have been idle for over 90 days; {branches.Merged} are fully merged.")
                .See(branches.Items.Where(b => b.Merged).Take(10).Select(b => $"{b.Name} (merged, idle {b.IdleDays} days)"))
                .Do("List the remote branches that are fully merged into the default branch, with their last commit date and author.",
                    "Give me the list and the delete commands. Do not delete a branch yourself.")
                .Person("Delete the merged ones, and ask each owner about the unmerged ones.", "Turn on automatic deletion of a branch when its pull request merges.")
                .Done("Only branches someone is working on remain.");
    }

    // =================================================================================================================
    //  TEAM
    // =================================================================================================================

    private static void Team(Facts f, Adder add)
    {
        var p = f.R.People;
        var bus = p.BusFactor;
        if (!f.Solo && bus.FilesConsidered > 0 && bus.Value <= 2)
            add("team-bus-factor", "team", bus.Value <= 1 ? 1 : 2, "L", "Spread knowledge of the code beyond " + (bus.Value <= 1 ? "one person" : "two people"),
                    $"The bus factor is {bus.Value}: without the {(bus.Value <= 1 ? "person" : "people")} named below, more than half of the source files have nobody left who wrote them.")
                .See(bus.People.Select(n => "author: " + n)
                    .Concat(f.R.Code.Directories.Where(d => d.OwnerPct >= 70 && d.Path != "(root)" && d.Files >= 3).Take(6).Select(d => $"{d.Path}/ ({d.OwnerPct:0}% of changes by one person)")))
                .Do("For each directory listed, write a short guide under `docs/`: what it is for, where execution enters, how to run and test it, and what is easy to get wrong.",
                    "Write it from the code. Mark every statement you had to guess, so the author can correct it.",
                    "Propose a second owner for each directory in CODEOWNERS and ask me for the name.")
                .Person("Have the named people review the guides.", "Rotate reviews so a second person reads every change in those directories.")
                .Done("Every directory listed has a guide its author has confirmed, and two owners.");

        if (bus.OrphanedPct > 10 && bus.Orphans.Count > 0)
            add("team-orphans", "team", 2, "L", "Adopt the orphaned code",
                    $"{bus.OrphanedPct:0}% of the source files were written by people who have not committed for over a year.")
                .See(bus.Orphans.Take(8).Select(o => $"{o.Path} ({o.Lines:N0} lines, author silent for {o.OwnerIdleDays / 365.25:0.#} years)"))
                .Do("For each file, write down what it does and what calls it, and add tests that pin down its behaviour.",
                    "Say which files look unused, with the evidence. Do not delete any.")
                .Person("Give each file an owner before it has to be changed in a hurry.")
                .Done("Every file listed has a description, tests and a named owner.");

        if (p.TotalPeople >= 10 && p.OneAndDonePct > 60)
            add("com-onboarding", "promotion", 2, "M", "Make a second contribution easier than the first",
                    $"{p.OneAndDonePct:0}% of the {p.TotalPeople:N0} contributors committed once and never again.")
                .Do("Write or tighten the contributing guide: set-up in one command, how to run the tests, and what a good pull request looks like.",
                    "Add a dev container or a set-up script so that a new clone builds without reading anything.",
                    "List ten small, self-contained tasks from the TODO markers and the fix magnets in this report, written so a newcomer could pick one up.")
                .Person("File those tasks as issues labelled for newcomers, and answer first pull requests within a few days.")
                .Done("A new clone builds and passes its tests by following the guide alone.");
    }

    // =================================================================================================================
    //  AI GOVERNANCE (the facts come from AiContributionService)
    // =================================================================================================================

    private static void Ai(Facts f, Adder add)
    {
        var ai = f.R.Ai;
        AiComparison? Row(string key) => ai.Comparison.FirstOrDefault(c => c.Key == key);

        if (ai.SecretsIntroduced > 0)
            add("ai-secrets", "ai", 1, "S", "Stop agents committing credentials",
                    $"{ai.SecretsIntroduced} credential-shaped value{S(ai.SecretsIntroduced)} entered the history in commits that declare an AI agent.")
                .Do("Add a secret scan as a pre-commit hook, so it runs on the agent's commits as on anyone's.",
                    "Add to the agent instructions: never read `.env` or other secret files, never write a credential into a tracked file, use placeholders in examples.",
                    "Where the agent's own settings can deny reading paths, deny the secret files there too.")
                .Person("Rotate the credentials found (see the security recommendations).")
                .Done("An agent's commit that contains a token-shaped string is refused by the hook.");

        if (ai.AgentDirectCommits > 0)
            add("ai-review-gate", "ai", f.Solo ? 3 : ai.AgentDirectCommits >= 5 ? 1 : 2, "S", "Have a person review what an agent commits",
                    $"{ai.AgentDirectCommits:N0} commit{S(ai.AgentDirectCommits)} authored by an agent's own account sit{(ai.AgentDirectCommits == 1 ? "s" : "")} on the default branch with no pull request reference. Either nobody reviewed them, or they were rebase-merged, which leaves no trace.")
                .Do("Add to the agent instructions: work on a branch, open a pull request, never push to the default branch.",
                    "Add a pull request template with a line for which agent was used and what the person checked.")
                .Person("Protect the default branch so that it only accepts pull requests with one human approval.")
                .Done("Agent-authored commits reach the default branch only through an approved pull request.");

        if (ai.Tooling.Where(t => t.AtHead && t.Kind == "local").Select(t => t.Path).ToList() is { Count: > 0 } local)
            add("ai-local-settings", "ai", 2, "S", "Remove one person's agent files from the repository",
                    $"{local.Count} file{S(local.Count)} that an agent keeps for one person on one machine {IsAre(local.Count)} tracked: local settings, chat history or caches. They can hold paths, prompts and tokens.")
                .See(local.Take(10))
                .Do("Stop tracking each file with `git rm --cached`.", "Add its pattern to `.gitignore`.", "Read each file first and tell me if it holds anything that looks like a credential, without printing it.")
                .Done("`git ls-files` lists none of them.");

        if (ai.Commits > 0 && !ai.HasInstructions)
            add("ai-instructions", "ai", 2, "S", "Give the agents written instructions",
                    $"{ai.Commits:N0} commits declare an AI agent, and the repository has no instruction file for one. Each session starts by guessing how the project is built and what its rules are.")
                .See(ai.Agents.Take(5).Select(a => $"agent: {a.Agent} ({a.Commits} commits)"))
                .Do("Add `AGENTS.md` at the root: what the project is, how the folders are laid out, and the exact commands to build, test and lint. Run each command to check that it works.",
                    "Add the rules a reviewer would otherwise repeat: conventions, what must not be touched, small commits, tests with every change, no secrets.",
                    "If a tool needs a file of its own name, make that file a one-line pointer to `AGENTS.md`.")
                .Done("A new agent session can build and test the project from `AGENTS.md` alone.");

        if (ai.Level == "configured" && ai.Tooling.Any(t => t.AtHead))
            add("ai-disclosure", "ai", 3, "S", "Agree how AI help is disclosed in commits",
                    "The repository is set up for an AI agent, and not one commit declares one. The share of AI-written code cannot be measured, and a reviewer cannot tell which changes to read with that in mind.")
                .See(ai.Tooling.Where(t => t.AtHead).Take(6).Select(t => $"{t.Path} ({t.Agent})"))
                .Do("Add a line to the contributing guide: commits made with an agent keep the agent's `Co-authored-by` trailer.",
                    "Check the agent settings in the repository for an option that removes attribution, and tell me if one is set.")
                .Person("Decide whether squash merges should keep the trailers, and set the merge message default accordingly.")
                .Done("The convention is written down.");

        if (ai.ComparisonReliable && Row("tests") is { Tone: "warn" } tests)
            add("ai-tests", "ai", 2, "S", "Require tests with every agent change",
                    $"{tests.Ai:0}% of AI-declared code commits also change a test, against {tests.Others:0}% of the others.")
                .Do("Add to the agent instructions: a change to code is not finished until a test that fails without it passes with it.",
                    "Name the test command and where tests live, so the agent does not have to find out.")
                .Person("Send back agent pull requests that change code and no test.")
                .Done("The instruction is in the repository.");

        if (ai.ComparisonReliable && (Row("giant") is { Tone: "warn" } || Row("size") is { Tone: "warn" }))
            add("ai-large-changes", "ai", 3, "S", "Ask agents for smaller changes",
                    $"AI-declared commits are larger than the others: a median of {Row("size")?.Ai:N0} changed lines against {Row("size")?.Others:N0}, and {Row("giant")?.Ai:0.#}% are giant against {Row("giant")?.Others:0.#}%.")
                .Do("Add to the agent instructions: one purpose for each commit, no reformatting of lines it did not need to change, and a plan first when a task touches more than a handful of files.")
                .Done("The instruction is in the repository.");

        if (ai.ComparisonReliable && Row("reverted") is { Tone: "warn" } reverted)
            add("ai-reverts", "ai", 2, "M", "Find out why agent changes are reverted more often",
                    $"{reverted.Ai:0.#}% of AI-declared commits were later reverted, against {reverted.Others:0.#}% of the others.")
                .Do("List the reverted commits that declare an agent, and for each say what went wrong and what check would have caught it.",
                    "Turn the checks that repeat into rules in the agent instructions or steps in CI.")
                .Done("You have reported the causes, and the checks are in place.");

        if (ai.Level is "heavy" or "dominant" && ai.Files.Count > 0)
            add("ai-ownership", "ai", 2, "L", "Make sure a person can explain the AI-written code",
                    $"An estimated {ai.HeadPct:0}% of the source code at HEAD came from commits that declare an AI agent, made by {ai.PeopleUsing} {(ai.PeopleUsing == 1 ? "person" : "people")}.")
                .See(ai.Files.Take(8).Select(x => $"{x.Path} ({x.AiPct:0}% of its history, {x.Lines:N0} lines)"))
                .Do("For each file listed, write down what it does, what calls it, and what it assumes.",
                    "Flag anything you cannot explain, anything that looks unused, and any code that repeats what another file already does.",
                    "Add tests where a file has none.")
                .Person("Walk through the notes with someone who did not prompt the code.")
                .Done("Every file listed has notes a second person has read, and tests.");
    }

    // =================================================================================================================
    //  RELEASES
    // =================================================================================================================

    private static void Releases(Facts f, Adder add)
    {
        var rel = f.R.Activity.Releases;
        if (rel.Tags == 0 && f.Commits >= 50)
            add("rel-none", "release", f.Public && f.Commits >= 200 ? 2 : 3, "S", "Tag releases",
                    $"{f.Commits:N0} commits and not one tag. Nobody can say which commit is safe to depend on.")
                .Do("Add a short release section to the README or contributing guide: semantic versions, tags named `v1.2.3`, and where the release notes go.",
                    "Tell me which commit you would tag as the first release and why. Do not create or push a tag yourself.")
                .Person("Create the first tag and release.")
                .Done("The process is written down and the first release exists.");

        if (rel is { DaysSinceLast: > 180, UnreleasedCommits: > 20 })
            add("rel-unreleased", "release", 2, "S", "Cut a release",
                    $"{rel.UnreleasedCommits:N0} commits have landed since the last tag, {rel.DaysSinceLast:N0} days ago.")
                .Do("Write release notes for everything since the last tag, grouped into added, changed, fixed and removed, in words a user would understand.",
                    "Say whether the changes call for a major, minor or patch version, and why.")
                .Person("Tag and publish the release.")
                .Done("The notes are ready and the version is agreed.");

        if (rel.Tags > 0 && f.Workflows.Count > 0 && !f.Workflows.Any(w => TagTrigger().IsMatch(w.Text)) && !f.CiHas(ReleaseTools))
            add("rel-automation", "release", 3, "M", "Automate the release",
                    $"{rel.Tags:N0} tags, and no workflow runs when one is pushed. Each release is built and published by hand.")
                .See(f.R.Quality.Dependencies.Ecosystems.Select(e => "ecosystem: " + e))
                .Do("Add a workflow that runs when a version tag is pushed: build, test, then create the release with generated notes.",
                    "If the project is a package, publish it from that workflow with the registry's trusted publishing (OIDC), not a long-lived token.",
                    "Give the workflow only the permissions those steps need.")
                .Person("Register the workflow as a trusted publisher at the package registry, if there is one.")
                .Done("Pushing a tag produces a release with notes and artefacts, with nothing done by hand.");

        if (rel.Tags > 0 && !f.Check("changelog"))
            add("rel-changelog", "release", 3, "S", "Keep a changelog",
                    $"{rel.Tags:N0} tags and no changelog. Users have to read the commit log to learn what changed.")
                .Do("Add `CHANGELOG.md` in the Keep a Changelog layout, with an Unreleased section at the top.",
                    "Fill in the last few releases from the commits between their tags.",
                    "Add a line to the pull request template asking for a changelog entry.")
                .Done("`CHANGELOG.md` covers the recent releases and has an Unreleased section.");

        if (rel.Tags >= 5 && rel.SemverPct < 50)
            add("rel-semver", "release", 3, "S", "Use one version scheme for tags",
                    $"Only {rel.SemverPct:0}% of the tags look like a semantic version.")
                .Do("Write down the tag scheme in the contributing guide: `vMAJOR.MINOR.PATCH`, and what each part means for this project.")
                .Done("The scheme is written down, and the next tag follows it.");
    }

    // =================================================================================================================
    //  VISIBILITY: can someone find it, and understand it once they have
    // =================================================================================================================

    private static void Visibility(Facts f, Adder add)
    {
        var r = f.R;
        if (!f.Check("readme"))
            add("vis-readme", "visibility", 1, "M", "Write a README",
                    "There is no README. A visitor cannot tell what this is or how to run it.")
                .Do("Write `README.md`: one sentence on what the project is and who it is for, how to install and run it, one short example, how to run the tests, and the licence.",
                    "Check every command in it by running it.")
                .Done("Someone new can go from clone to a running project with the README alone.");
        else if (f.Readme is { } readme)
        {
            var text = readme.Text;
            var lines = text.Count(c => c == '\n') + 1;
            var missing = new List<string>();
            if (lines < 25) missing.Add($"it is {lines} lines long");
            if (!ReadmeHowTo().IsMatch(text)) missing.Add("no section on installing, running or using it");
            if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains(".. code", StringComparison.Ordinal) && !text.Contains("\n    ", StringComparison.Ordinal)) missing.Add("no command or code example");
            if (f.Check("license") && !text.Contains("licen", StringComparison.OrdinalIgnoreCase)) missing.Add("no mention of the licence");
            if (missing.Count >= 2 || lines < 12)
                add("vis-readme-thin", "visibility", 2, "M", "Fill out the README",
                        "The README does not yet take a visitor from finding the project to running it.")
                    .See(missing.Prepend(readme.Path))
                    .Do("Open with one sentence on what the project does and who it is for.",
                        "Add how to install it, how to run it, and one short example whose output is shown.",
                        "Add how to run the tests, where to ask for help, and the licence.",
                        "Run every command you write down.")
                    .Done("Someone new can go from clone to a running project with the README alone.");

            var images = ReadmeImage().Matches(text).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToList();
            static bool Badge(string url) => url.Contains("shields.io", StringComparison.OrdinalIgnoreCase) || url.Contains("badge", StringComparison.OrdinalIgnoreCase);
            if (f.Public && !images.Any(Badge))
                add("vis-badges", "visibility", 3, "S", "Show the project's state at the top of the README",
                        "The README has no badges. A visitor cannot see at a glance whether the build passes or what the latest version is.")
                    .Do(f.HasCi ? "Add the CI status badge under the title." : "Once CI exists, add its status badge under the title.",
                        "Add the latest-release badge and, if it is a package, the registry's version badge.",
                        "Add the ARK score badge: its Markdown is at the top of this report, under Badge.")
                    .Done("The badges render and link to what they describe.");

            if (f.Public && r.Code.Languages.Any(l => UiLanguages.Contains(l.Name) && l.Pct >= 5) && !images.Any(u => !Badge(u)))
                add("vis-demo", "visibility", 3, "S", "Show what it looks like",
                        "The project has a user interface and the README shows no screenshot. Most visitors decide from a picture.")
                    .Do("Add a `docs/` folder for images and a place near the top of the README for one screenshot or a short recording.",
                        "Tell me which screen best shows what the project does.")
                    .Person("Take the screenshot or recording and commit it. Check that it shows no private data.")
                    .Done("The README shows the product in its first screen.");
        }

        if (!f.Check("license"))
            add("vis-license", "visibility", f.Public ? 1 : 3, "S", f.Public ? "Add a licence" : "State the terms the code is under",
                    f.Public ? "The repository is public and has no licence file. By default nobody else may use, change or share the code."
                             : "There is no licence file. Even a private repository should say who owns the code and who may use it.")
                .Do("Do not choose a licence yourself. Once I tell you which, add its full standard text as `LICENSE` at the root.",
                    "Name it in the README and in the package manifests' licence field.")
                .Person(f.Public ? "Choose the licence (MIT and Apache-2.0 are the usual permissive ones; GPL-3.0 requires changes to stay open)." : "Decide the wording: a proprietary notice, or a licence.")
                .Done("`LICENSE` exists and the host shows the licence on the repository page.");

        if (f.Meta is { } meta)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(meta.Description)) missing.Add("no description");
            if (f.Public && meta.Topics.Count == 0) missing.Add("no topics");
            if (f.Public && string.IsNullOrWhiteSpace(meta.Homepage)) missing.Add("no website link");
            if (missing.Count > 0)
                add("vis-about", "visibility", string.IsNullOrWhiteSpace(meta.Description) ? 2 : 3, "S", "Fill in the repository's About panel",
                        "The description and topics are what search and listings show. " + (f.Public ? "Without them the repository is hard to find." : "Without a description, colleagues cannot tell what this repository is from a list."))
                    .See(missing.Concat(r.Code.Languages.Where(l => PathClassifier.IsProgrammingLanguage(l.Name)).Take(3).Select(l => "language: " + l.Name)))
                    .Do("Propose a description of under 120 characters that says what the project does, taken from the README.",
                        f.Public ? "Propose five to eight topics: the languages, the framework, and the problem it solves." : "Propose two or three topics that colleagues would search for.",
                        f.GitHub ? "Give me the `gh repo edit` command with `--description`, `--add-topic` and `--homepage`. Do not run it." : "Give me the values to enter in the repository settings.")
                    .Person(f.GitHub ? "Run the command, and upload a social preview image in the repository settings." : "Enter the values in the repository settings.")
                    .Done("The repository page shows a description" + (f.Public ? ", topics and a link." : "."));
        }

        if (r.Overview.Lines > 20_000 && !f.Paths.Any(p => p.StartsWith("docs/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("doc/", StringComparison.OrdinalIgnoreCase)) && f.Check("readme"))
            add("vis-docs", "visibility", 3, "M", "Add documentation beyond the README",
                    $"{r.Overview.Lines:N0} lines of files and no `docs/` folder. The README cannot carry a project this size.")
                .See(r.Code.Directories.Take(6).Select(d => $"{d.Path}/ ({d.Files:N0} files)"))
                .Do("Add `docs/architecture.md`: the main parts, what each is responsible for, and how a request or a run flows through them. One paragraph for each directory listed.",
                    "Write it from the code and mark anything you had to guess.",
                    "Link it from the README.")
                .Person("Have someone who knows the code correct the guesses.")
                .Done("A newcomer can find which directory to open for a given change.");

        if (f.Public && f.Dormant && !r.Repo.IsArchived)
            add("vis-status", "visibility", 3, "S", "Say whether the project is still maintained",
                    $"Nothing has been committed for {r.Activity.DaysSinceLastCommit:N0} days, and the repository is not archived. Visitors cannot tell whether to rely on it.")
                .Do("Add a status line at the top of the README. Ask me which is true: maintained, looking for maintainers, or finished.")
                .Person("If it is finished, archive the repository so the host says so too.")
                .Done("The README's first screen states the project's status.");
    }

    // =================================================================================================================
    //  PROMOTION AND COMMUNITY
    // =================================================================================================================

    private static void Promotion(Facts f, Adder add)
    {
        var r = f.R;
        var open = f.Public || f.Team;

        if (open && !f.Check("contributing"))
            add("com-contributing", "promotion", 3, "S", "Write a contributing guide",
                    f.Public ? "There is no CONTRIBUTING file. Someone who wants to help has to guess how." : $"{r.People.TotalPeople:N0} people commit here and nothing says how a change should be made.")
                .Do($"Add `CONTRIBUTING.md`: how to set up, the exact build and test commands ({f.BuildAndTest()}), the branch and commit conventions the history already follows, and how a change gets reviewed.",
                    "Run every command you write down.")
                .Done("The guide exists and its commands work on a new clone.");

        if (open && !f.Check("templates"))
            add("com-templates", "promotion", 3, "S", "Add issue and pull request templates",
                    "Reports and pull requests arrive in whatever shape their author chose, and the first reply is usually a request for the missing facts.")
                .Do(f.GitHub ? "Add issue forms under `.github/ISSUE_TEMPLATE/` for a bug report and a feature request, and `.github/pull_request_template.md`."
                             : "Add an issue template for a bug report and one for a feature request, and a merge request template.",
                    "Keep each to the questions that are always asked: what happened, what was expected, how to reproduce it, which version.")
                .Done("Opening an issue or a pull request offers the template.");

        if (f.Public && r.People.TotalPeople >= 3 && !f.Check("conduct"))
            add("com-conduct", "promotion", 3, "S", "Add a code of conduct",
                    "The project is public with several contributors, and has no code of conduct.")
                .Do("Add `CODE_OF_CONDUCT.md` with the Contributor Covenant text, and ask me for the contact address to put in it.")
                .Done("The file exists and names a real contact.");

        if (f.Public && r.Repo.Stars is >= 50 && !f.Has(".github/FUNDING.yml"))
            add("com-funding", "promotion", 3, "S", "Give people a way to support the project",
                    $"{r.Repo.Stars:N0} stars and no funding file, so the host shows no Sponsor button.")
                .Do("Add `.github/FUNDING.yml` once I tell you which platforms and account names to list.")
                .Person("Set up the sponsorship account and give me its name.")
                .Done("The repository shows a Sponsor button.");

        if (f.Public && !r.Repo.IsArchived && r.Activity.DaysSinceLastCommit <= 180 && r.Repo.Stars is < 100 && f.Check("readme") && f.CodeFiles >= 3)
            add("pro-reach", "promotion", 3, "M", "Tell people the project exists",
                    $"The project is public and active, with {r.Repo.Stars:N0} star{S(r.Repo.Stars ?? 0)} and {r.Repo.Forks ?? 0:N0} fork{S(r.Repo.Forks ?? 0)}. Good code that nobody has heard of stays unused.")
                .Do("Rewrite the first screen of the README as a pitch: what it does in one sentence, who it is for, and the three lines that get it running.",
                    "Fill in `description`, `keywords`, `repository` and `homepage` in the package manifests, so a registry page leads back here.",
                    "Draft a short announcement (what it is, who it is for, how to try it in one command, what is next) and show it to me. Do not post it anywhere.")
                .Person("Publish the package to its registry, if it is one.",
                    "Post the announcement where the people it is for already are, and add the project to the relevant curated lists.",
                    "Upload a social preview image, and turn on Discussions if you want questions kept out of the issue tracker.")
                .Done("The README's first screen makes the case, and the announcement is ready to post.");
    }
}
