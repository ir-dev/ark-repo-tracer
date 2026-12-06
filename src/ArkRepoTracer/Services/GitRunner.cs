using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ArkRepoTracer.Models;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>How a credential is presented to one host for one git process.</summary>
public sealed record GitAuth(string Host, RepoCredential Credential, RepoProvider Provider);

public sealed record GitResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Ok => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Runs git as a child process in a sealed-off environment:
/// the host's own git configuration and credential helpers are never read (so the host's stored logins cannot
/// leak into a visitor's trace), git may not prompt, only https transport is allowed, hooks cannot run, and a
/// lent credential travels in the child's environment for one host only, never on a command line or on disk.
/// </summary>
public sealed class GitRunner
{
    private readonly TracerOptions _options;
    private readonly string _emptyConfig;

    public GitRunner(IOptions<TracerOptions> options, WorkspaceManager workspace)
    {
        _options = options.Value;
        _emptyConfig = workspace.EmptyGitConfigPath;
    }

    private ProcessStartInfo Build(string? workDir, IEnumerable<string> args, GitAuth? auth, bool redirectStdin)
    {
        var psi = new ProcessStartInfo(_options.GitPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workDir is not null) psi.WorkingDirectory = workDir;

        foreach (var kv in new (string, string)[]
        {
            ("credential.helper", ""),
            ("core.askPass", ""),
            ("protocol.allow", "never"),
            ("protocol.https.allow", "always"),
            ("protocol.file.allow", _options.AllowLocalPaths ? "always" : "never"),
            ("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            ("core.quotePath", "false"),
            ("core.fsmonitor", "false"),
            ("gc.auto", "0"),
            ("maintenance.auto", "false"),
            ("http.lowSpeedLimit", "1000"),
            ("http.lowSpeedTime", "90"),
            ("log.showSignature", "false"),
            ("diff.renameLimit", "2000"),
        })
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"{kv.Item1}={kv.Item2}");
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        var env = psi.Environment;
        foreach (var key in env.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
                                                k is "SSH_ASKPASS" or "GCM_INTERACTIVE").ToList())
            env.Remove(key);
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = _emptyConfig;
        env["GIT_ASKPASS"] = "";
        env["GCM_INTERACTIVE"] = "never";
        env["GIT_LFS_SKIP_SMUDGE"] = "1";
        env["GIT_OPTIONAL_LOCKS"] = "0";
        env["GIT_NO_REPLACE_OBJECTS"] = "1";
        env["LC_ALL"] = "C";
        env["LANG"] = "C";

        if (auth is not null && auth.Credential.TryGetSecret(out var secret))
        {
            var user = auth.Credential.Username ?? auth.Provider switch
            {
                RepoProvider.GitHub or RepoProvider.Gist => "x-access-token",
                RepoProvider.GitLab => "oauth2",
                RepoProvider.Bitbucket => "x-token-auth",
                _ => "git",
            };
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}"));
            // The header is bound to this one host, and with a credential in play git may not follow redirects at all.
            env["GIT_CONFIG_COUNT"] = "2";
            env["GIT_CONFIG_KEY_0"] = $"http.https://{auth.Host}/.extraHeader";
            env["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {basic}";
            env["GIT_CONFIG_KEY_1"] = "http.followRedirects";
            env["GIT_CONFIG_VALUE_1"] = "false";
        }
        return psi;
    }

    /// <summary>Runs git to completion and returns its output (bounded to <paramref name="maxOutputChars"/>).</summary>
    public async Task<GitResult> RunAsync(string? workDir, IEnumerable<string> args, GitAuth? auth = null,
        TimeSpan? timeout = null, CancellationToken ct = default, int maxOutputChars = 64 * 1024 * 1024)
    {
        using var process = new Process { StartInfo = Build(workDir, args, auth, redirectStdin: false) };
        process.Start();
        var stdout = ReadBoundedAsync(process.StandardOutput, maxOutputChars);
        var stderr = ReadBoundedAsync(process.StandardError, 64 * 1024);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (ct.IsCancellationRequested) throw;
            timedOut = true;
        }
        var o = await stdout;
        var e = await stderr;
        return new GitResult(timedOut ? -1 : process.ExitCode, o, e, timedOut);
    }

    /// <summary>Starts git and hands back its output stream for the caller to read as it arrives.</summary>
    public GitStream Stream(string? workDir, IEnumerable<string> args, bool withStdin = false)
    {
        var process = new Process { StartInfo = Build(workDir, args, null, withStdin) };
        process.Start();
        return new GitStream(process);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buffer = new char[16 * 1024];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
            if (sb.Length < maxChars) sb.Append(buffer, 0, Math.Min(read, maxChars - sb.Length));
        return sb.ToString();
    }

    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}

/// <summary>A running git process whose stdout is being consumed incrementally.</summary>
public sealed class GitStream : IDisposable
{
    private readonly Process _process;
    private readonly Task<string> _stderr;

    internal GitStream(Process process)
    {
        _process = process;
        _stderr = Task.Run(async () =>
        {
            var sb = new StringBuilder();
            var buffer = new char[4096];
            int read;
            while ((read = await process.StandardError.ReadAsync(buffer)) > 0)
                if (sb.Length < 16 * 1024) sb.Append(buffer, 0, read);
            return sb.ToString();
        });
    }

    public StreamReader Output => _process.StandardOutput;
    public Stream RawOutput => _process.StandardOutput.BaseStream;
    public StreamWriter Input => _process.StandardInput;

    public void Stop() => GitRunner.Kill(_process);

    public async Task<(int ExitCode, string StdErr)> FinishAsync()
    {
        await _process.WaitForExitAsync();
        return (_process.ExitCode, await _stderr);
    }

    public void Dispose()
    {
        GitRunner.Kill(_process);
        _process.Dispose();
    }
}

/// <summary>Owns the scratch space clones live in, and makes sure nothing outlives its trace.</summary>
public sealed class WorkspaceManager
{
    private readonly string _root;
    private readonly ILogger<WorkspaceManager> _log;
    private readonly ConcurrentDictionary<string, byte> _inUse = new(StringComparer.Ordinal);

    public WorkspaceManager(IOptions<TracerOptions> options, ILogger<WorkspaceManager> log)
    {
        _log = log;
        var configured = options.Value.WorkPath;
        _root = Path.Combine(string.IsNullOrWhiteSpace(configured) ? Path.GetTempPath() : configured, "ark-repo-tracer");
        Directory.CreateDirectory(_root);
        EmptyGitConfigPath = Path.Combine(_root, "empty.gitconfig");
        File.WriteAllText(EmptyGitConfigPath, "");
    }

    public string EmptyGitConfigPath { get; }

    public string Create(string jobId)
    {
        var dir = Path.Combine(_root, "trace-" + jobId);
        _inUse[dir] = 0;
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Ends a trace's use of its folder and deletes it. True only when the folder was looked for afterwards and
    /// is gone. When it is not, the folder is no longer in use, so the next sweep takes it.
    /// </summary>
    public bool Release(string dir)
    {
        var gone = Delete(dir);
        _inUse.TryRemove(dir, out _);
        return gone;
    }

    /// <summary>
    /// Clones that outlived their trace: left by a crash or a restart, or by a deletion that failed at the time.
    /// The folders of traces that are running now are not touched.
    /// </summary>
    public int PurgeLeftovers()
    {
        var n = 0;
        foreach (var dir in Directory.EnumerateDirectories(_root, "trace-*"))
            if (!_inUse.ContainsKey(dir) && Delete(dir)) n++;
        return n;
    }

    /// <summary>Deletes a folder and everything in it, and checks that it is gone.</summary>
    public bool Delete(string dir)
    {
        if (!Directory.Exists(dir)) return true;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                // Pack files are written read-only; clear that so the delete works everywhere.
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var attrs = File.GetAttributes(f);
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, attrs & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(dir, recursive: true);
                return !Directory.Exists(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 * (attempt + 1));
                if (attempt == 2) _log.LogWarning("Could not remove trace workspace {Dir}: {Error}", Path.GetFileName(dir), ex.Message);
            }
        }
        return false;
    }

    public static long DirectorySize(string dir)
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch (IOException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return total;
    }
}
