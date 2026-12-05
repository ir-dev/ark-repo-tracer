using System.Collections.Frozen;

namespace ArkRepoTracer.Analysis;

public enum FileKind { Code, Test, Docs, Config, Build, Generated, Asset, Other }

/// <summary>Everything the tracer infers from a path alone: language, role, and whether it should be there at all.</summary>
public static class PathClassifier
{
    private static readonly FrozenDictionary<string, string> Languages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#", [".cshtml"] = "Razor", [".razor"] = "Razor", [".vb"] = "Visual Basic", [".fs"] = "F#", [".fsx"] = "F#",
        [".js"] = "JavaScript", [".mjs"] = "JavaScript", [".cjs"] = "JavaScript", [".jsx"] = "JavaScript",
        [".ts"] = "TypeScript", [".tsx"] = "TypeScript", [".mts"] = "TypeScript", [".cts"] = "TypeScript",
        [".vue"] = "Vue", [".svelte"] = "Svelte", [".astro"] = "Astro",
        [".py"] = "Python", [".pyi"] = "Python", [".ipynb"] = "Jupyter", [".rb"] = "Ruby", [".erb"] = "Ruby", [".php"] = "PHP",
        [".java"] = "Java", [".kt"] = "Kotlin", [".kts"] = "Kotlin", [".scala"] = "Scala", [".groovy"] = "Groovy", [".clj"] = "Clojure",
        [".go"] = "Go", [".rs"] = "Rust", [".swift"] = "Swift", [".m"] = "Objective-C", [".mm"] = "Objective-C", [".dart"] = "Dart",
        [".c"] = "C", [".h"] = "C/C++ header", [".cc"] = "C++", [".cpp"] = "C++", [".cxx"] = "C++", [".hpp"] = "C++", [".hh"] = "C++",
        [".zig"] = "Zig", [".nim"] = "Nim", [".lua"] = "Lua", [".pl"] = "Perl", [".pm"] = "Perl", [".r"] = "R", [".jl"] = "Julia",
        [".ex"] = "Elixir", [".exs"] = "Elixir", [".erl"] = "Erlang", [".hs"] = "Haskell", [".ml"] = "OCaml", [".elm"] = "Elm",
        [".sh"] = "Shell", [".bash"] = "Shell", [".zsh"] = "Shell", [".fish"] = "Shell", [".ps1"] = "PowerShell", [".psm1"] = "PowerShell",
        [".bat"] = "Batch", [".cmd"] = "Batch", [".sql"] = "SQL", [".proto"] = "Protocol Buffers", [".graphql"] = "GraphQL", [".gql"] = "GraphQL",
        [".html"] = "HTML", [".htm"] = "HTML", [".css"] = "CSS", [".scss"] = "SCSS", [".sass"] = "SCSS", [".less"] = "Less",
        [".xaml"] = "XAML", [".axaml"] = "XAML", [".tf"] = "Terraform", [".hcl"] = "Terraform", [".bicep"] = "Bicep",
        [".yml"] = "YAML", [".yaml"] = "YAML", [".json"] = "JSON", [".jsonc"] = "JSON", [".xml"] = "XML", [".toml"] = "TOML",
        [".ini"] = "INI", [".cfg"] = "INI", [".conf"] = "INI", [".properties"] = "INI", [".env"] = "Env",
        [".md"] = "Markdown", [".mdx"] = "Markdown", [".rst"] = "reStructuredText", [".adoc"] = "AsciiDoc", [".tex"] = "TeX", [".txt"] = "Text",
        [".csproj"] = "MSBuild", [".fsproj"] = "MSBuild", [".vbproj"] = "MSBuild", [".props"] = "MSBuild", [".targets"] = "MSBuild", [".sln"] = "MSBuild", [".slnx"] = "MSBuild",
        [".gradle"] = "Gradle", [".cmake"] = "CMake", [".mk"] = "Makefile", [".sol"] = "Solidity", [".cob"] = "COBOL", [".f90"] = "Fortran",
        [".asm"] = "Assembly", [".s"] = "Assembly", [".pas"] = "Pascal", [".cr"] = "Crystal", [".v"] = "Verilog", [".vhd"] = "VHDL",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Languages that carry behaviour (the ones hotspots, ownership and tests are measured on).
    private static readonly FrozenSet<string> Markup = new[]
    {
        "YAML", "JSON", "XML", "TOML", "INI", "Env", "Markdown", "reStructuredText", "AsciiDoc", "TeX", "Text", "MSBuild", "Gradle",
        "CMake", "Makefile", "Jupyter",
    }.ToFrozenSet();

    private static readonly FrozenSet<string> BinaryExtensions = new[]
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tif", ".tiff", ".psd", ".ai", ".heic", ".avif",
        ".mp3", ".wav", ".ogg", ".flac", ".mp4", ".mov", ".avi", ".mkv", ".webm", ".m4a",
        ".zip", ".gz", ".tgz", ".bz2", ".xz", ".7z", ".rar", ".tar", ".jar", ".war", ".ear", ".nupkg", ".whl", ".apk", ".aab", ".ipa",
        ".exe", ".dll", ".so", ".dylib", ".pdb", ".obj", ".o", ".a", ".lib", ".class", ".pyc", ".wasm", ".bin", ".dat", ".db", ".sqlite",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".woff", ".woff2", ".ttf", ".otf", ".eot", ".icns", ".snk", ".pfx",
        ".p12", ".jks", ".keystore", ".der", ".cer", ".crt", ".mdb", ".dmg", ".iso", ".msi", ".parquet", ".onnx", ".pt", ".h5", ".npy",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] GeneratedDirs =
    [
        "node_modules/", "vendor/", "vendors/", "third_party/", "third-party/", "thirdparty/", "bower_components/", "dist/", "Pods/",
        "wwwroot/lib/", "packages/.pnpm/", ".yarn/", "__snapshots__/", "Migrations/", "migrations/", "generated/", "gen/", "__generated__/",
        "target/", "out/", ".next/", "coverage/",
    ];

    private static readonly string[] GeneratedSuffixes =
    [
        ".min.js", ".min.css", ".map", ".designer.cs", ".g.cs", ".g.i.cs", ".generated.cs", ".pb.go", "_pb2.py", ".pb.cc", ".pb.h",
        ".snap", ".lock", "-lock.json", "-lock.yaml", ".sum", ".bundle.js", "_generated.go", ".d.ts",
    ];

    private static readonly FrozenSet<string> Lockfiles = new[]
    {
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb", "bun.lock", "npm-shrinkwrap.json", "Cargo.lock", "go.sum",
        "poetry.lock", "Pipfile.lock", "uv.lock", "pdm.lock", "Gemfile.lock", "composer.lock", "packages.lock.json", "mix.lock",
        "pubspec.lock", "Podfile.lock", "flake.lock", "gradle.lockfile", "paket.lock",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> Manifests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["package.json"] = "npm", ["requirements.txt"] = "pip", ["pyproject.toml"] = "Python", ["Pipfile"] = "pip", ["setup.py"] = "pip",
        ["go.mod"] = "Go modules", ["Cargo.toml"] = "Cargo", ["pom.xml"] = "Maven", ["build.gradle"] = "Gradle", ["build.gradle.kts"] = "Gradle",
        ["Gemfile"] = "Bundler", ["composer.json"] = "Composer", ["packages.config"] = "NuGet", ["Directory.Packages.props"] = "NuGet",
        ["pubspec.yaml"] = "pub", ["Podfile"] = "CocoaPods", ["mix.exs"] = "Hex", ["Package.swift"] = "SwiftPM", ["paket.dependencies"] = "NuGet",
        ["environment.yml"] = "conda", ["deno.json"] = "Deno",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static string Extension(string path)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        return dot > slash + 1 ? path[dot..] : "";
    }

    public static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string TopDirectory(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? "(root)" : path[..slash];
    }

    /// <summary>The first two path levels: the "module" used to tell surprising coupling from the expected kind.</summary>
    public static string Module(string path)
    {
        var first = path.IndexOf('/');
        if (first < 0) return "(root)";
        var second = path.IndexOf('/', first + 1);
        return second < 0 ? path[..first] : path[..second];
    }

    public static string? Language(string path)
    {
        var name = FileName(path);
        if (name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)) return "Dockerfile";
        if (name.Equals("Makefile", StringComparison.OrdinalIgnoreCase) || name.Equals("GNUmakefile", StringComparison.OrdinalIgnoreCase)) return "Makefile";
        if (name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase)) return "CMake";
        if (name.Equals("Jenkinsfile", StringComparison.OrdinalIgnoreCase)) return "Groovy";
        return Languages.TryGetValue(Extension(path), out var lang) ? lang : null;
    }

    public static bool IsProgrammingLanguage(string? language) => language is not null && !Markup.Contains(language);

    public static bool IsBinaryExtension(string path) => BinaryExtensions.Contains(Extension(path));

    public static bool IsLockfile(string path) => Lockfiles.Contains(FileName(path));

    public static string? ManifestEcosystem(string path)
    {
        var name = FileName(path);
        if (Manifests.TryGetValue(name, out var eco)) return eco;
        if (name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return "pip";
        var ext = Extension(path);
        return ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) || ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase) ? "NuGet" : null;
    }

    public static bool IsDependencyFile(string path) => IsLockfile(path) || ManifestEcosystem(path) is not null;

    public static bool IsGenerated(string path)
    {
        foreach (var dir in GeneratedDirs)
            if (path.StartsWith(dir, StringComparison.Ordinal) || path.Contains("/" + dir, StringComparison.Ordinal)) return true;
        foreach (var suffix in GeneratedSuffixes)
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        return IsLockfile(path);
    }

    public static bool IsTest(string path)
    {
        var lower = path.ToLowerInvariant();
        if (lower.StartsWith("test/") || lower.StartsWith("tests/") || lower.StartsWith("spec/") || lower.StartsWith("e2e/") ||
            lower.Contains("/test/") || lower.Contains("/tests/") || lower.Contains("/__tests__/") || lower.Contains("/spec/") ||
            lower.Contains("/specs/") || lower.Contains("/e2e/") || lower.Contains("/testing/") || lower.Contains(".tests/") ||
            lower.Contains(".test/") || lower.Contains(".unittests/") || lower.Contains(".integrationtests/"))
            return true;
        var name = FileName(lower);
        var stem = name.Contains('.') ? name[..name.IndexOf('.')] : name;
        return name.Contains(".test.") || name.Contains(".spec.") || name.Contains("_test.") || name.Contains("_spec.") ||
               name.StartsWith("test_") || stem.EndsWith("tests") || stem.EndsWith("test") && stem.Length > 4 || stem.EndsWith("spec") && stem.Length > 4;
    }

    /// <summary>Tests, documentation, examples and fixtures: places where a credential-shaped value is usually a placeholder.</summary>
    public static bool IsFixturePath(string path)
    {
        if (IsTest(path) || IsDocs(path)) return true;
        var lower = path.ToLowerInvariant();
        return lower.Contains("example") || lower.Contains("sample") || lower.Contains("fixture") || lower.Contains("mock") ||
               lower.Contains("testdata") || lower.Contains("demo");
    }

    public static bool IsDocs(string path)
    {
        var lower = path.ToLowerInvariant();
        var ext = Extension(lower);
        return ext is ".md" or ".mdx" or ".rst" or ".adoc" or ".tex" || lower.StartsWith("docs/") || lower.StartsWith("doc/") ||
               lower.Contains("/docs/") || ext == ".txt" && !lower.Contains("requirements") && !lower.EndsWith("cmakelists.txt");
    }

    public static string? CiSystem(string path)
    {
        if (path.StartsWith(".github/workflows/", StringComparison.Ordinal)) return "GitHub Actions";
        if (path is ".gitlab-ci.yml" || path.StartsWith(".gitlab/ci/", StringComparison.Ordinal)) return "GitLab CI";
        if (path.StartsWith("azure-pipelines", StringComparison.OrdinalIgnoreCase) || path.StartsWith(".azure-pipelines/", StringComparison.Ordinal) ||
            path.StartsWith(".azuredevops/", StringComparison.Ordinal) && path.EndsWith(".yml", StringComparison.Ordinal)) return "Azure Pipelines";
        if (FileName(path) == "Jenkinsfile") return "Jenkins";
        if (path.StartsWith(".circleci/", StringComparison.Ordinal)) return "CircleCI";
        if (path is ".travis.yml") return "Travis CI";
        if (path is "bitbucket-pipelines.yml") return "Bitbucket Pipelines";
        if (path is ".drone.yml") return "Drone";
        if (path is "appveyor.yml" or ".appveyor.yml") return "AppVeyor";
        if (path.StartsWith(".buildkite/", StringComparison.Ordinal)) return "Buildkite";
        if (path.StartsWith(".teamcity/", StringComparison.Ordinal)) return "TeamCity";
        if (path.StartsWith(".woodpecker", StringComparison.Ordinal)) return "Woodpecker";
        return null;
    }

    public static FileKind Kind(string path)
    {
        if (IsGenerated(path)) return FileKind.Generated;
        if (IsBinaryExtension(path)) return FileKind.Asset;
        if (CiSystem(path) is not null) return FileKind.Build;
        if (IsTest(path)) return FileKind.Test;
        if (IsDocs(path)) return FileKind.Docs;
        var language = Language(path);
        if (language is "Dockerfile" or "Makefile" or "CMake" or "MSBuild" or "Gradle" or "Terraform" or "Bicep" || IsDependencyFile(path)) return FileKind.Build;
        if (IsProgrammingLanguage(language)) return FileKind.Code;
        if (language is not null) return FileKind.Config;
        return FileKind.Other;
    }

    /// <summary>Files that hold credentials by their nature. Returns what the file is, or null.</summary>
    public static string? SensitiveKind(string path)
    {
        var name = FileName(path).ToLowerInvariant();
        var ext = Extension(name);
        if (name is ".env" || name.StartsWith(".env.") && !(name.EndsWith(".example") || name.EndsWith(".sample") || name.EndsWith(".template") || name.EndsWith(".dist") || name.EndsWith(".defaults")))
            return "Environment file";
        if (name is "id_rsa" or "id_dsa" or "id_ecdsa" or "id_ed25519") return "SSH private key";
        if (ext is ".pem" or ".key" or ".ppk") return name.Contains("pub") || name.Contains("cert") || name.Contains("ca-") ? null : "Private key file";
        if (ext is ".pfx" or ".p12") return "Certificate with private key";
        if (ext is ".jks" or ".keystore") return "Java keystore";
        if (name is ".npmrc" or ".pypirc" or ".netrc" or "_netrc" or ".dockercfg") return "Credential store";
        if (name is "credentials.json" or "client_secret.json" or "service-account.json" or "serviceaccount.json" or "secrets.json" or "secrets.yml" or "secrets.yaml")
            return "Credential file";
        if (name.StartsWith("client_secret_") && ext == ".json") return "OAuth client secret";
        if (name is ".htpasswd") return "Password file";
        if (name.EndsWith(".publishsettings") || name.EndsWith(".pubxml.user")) return "Publish profile";
        if (name is "terraform.tfstate" || name.EndsWith(".tfstate") || name.EndsWith(".tfstate.backup")) return "Terraform state";
        if (name.EndsWith(".tfvars") && !name.Contains("example")) return "Terraform variables";
        if (name is "wp-config.php") return "WordPress config";
        if (name.EndsWith(".kdbx") || name.EndsWith(".agilekeychain")) return "Password vault";
        if (name is "appsettings.production.json" or "appsettings.prod.json") return "Production settings";
        return null;
    }

    /// <summary>Files that should have been ignored, not committed. Returns the kind of junk, or null.</summary>
    public static string? JunkKind(string path)
    {
        var name = FileName(path);
        if (name is ".DS_Store" or "Thumbs.db" or "desktop.ini") return "OS droppings";
        if (path.StartsWith("node_modules/", StringComparison.Ordinal) || path.Contains("/node_modules/", StringComparison.Ordinal)) return "node_modules";
        if (path.Contains("/bin/Debug/", StringComparison.Ordinal) || path.Contains("/bin/Release/", StringComparison.Ordinal) ||
            path.StartsWith("bin/Debug/", StringComparison.Ordinal) || path.StartsWith("bin/Release/", StringComparison.Ordinal) ||
            path.Contains("/obj/Debug/", StringComparison.Ordinal) || path.Contains("/obj/Release/", StringComparison.Ordinal) ||
            path.StartsWith("obj/", StringComparison.Ordinal)) return "Build output";
        if (path.Contains("__pycache__/", StringComparison.Ordinal) || name.EndsWith(".pyc", StringComparison.Ordinal)) return "Python bytecode";
        if (path.StartsWith(".idea/", StringComparison.Ordinal) || path.StartsWith(".vs/", StringComparison.Ordinal) ||
            name.EndsWith(".suo", StringComparison.Ordinal) || name.EndsWith(".csproj.user", StringComparison.Ordinal) ||
            name.EndsWith(".swp", StringComparison.Ordinal)) return "Editor state";
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return "Log files";
        if (name.EndsWith(".class", StringComparison.Ordinal) || name.EndsWith(".o", StringComparison.Ordinal) || name.EndsWith(".obj", StringComparison.Ordinal)) return "Compiled objects";
        if (name.EndsWith(".orig", StringComparison.Ordinal) || name.EndsWith(".rej", StringComparison.Ordinal) || name.EndsWith(".bak", StringComparison.Ordinal) ||
            name.EndsWith("~", StringComparison.Ordinal)) return "Merge and backup leftovers";
        return null;
    }
}
