namespace ArkRepoTracer.Services;

/// <summary>The "Tracer" configuration section. Every value has a safe default.</summary>
public sealed class TracerOptions
{
    /// <summary>Where finished reports and the trace record are kept. Relative paths are under the content root.</summary>
    public string DataPath { get; set; } = "App_Data";

    /// <summary>The data folder as a full path.</summary>
    public string DataRoot(string contentRoot) => Path.IsPathRooted(DataPath) ? DataPath : Path.Combine(contentRoot, DataPath);

    /// <summary>Where clones live while a trace runs. Empty = the system temp folder.</summary>
    public string WorkPath { get; set; } = "";

    public string GitPath { get; set; } = "git";

    public int MaxConcurrentTraces { get; set; } = 2;
    public int MaxQueuedTraces { get; set; } = 20;

    /// <summary>A clone that grows past this is stopped.</summary>
    public int MaxRepoSizeMb { get; set; } = 4096;

    public int CloneTimeoutMinutes { get; set; } = 30;

    /// <summary>Time budget for reading every diff in history (secrets, debt markers). Past it the scan is marked partial.</summary>
    public int PatchScanMinutes { get; set; } = 20;

    /// <summary>Files larger than this are not read line by line at HEAD.</summary>
    public int MaxLineCountFileKb { get; set; } = 1024;

    /// <summary>Allow repositories on private or loopback addresses (self-hosted forges on an intranet).</summary>
    public bool AllowPrivateHosts { get; set; }

    /// <summary>Allow local paths and file:// (development and tests only).</summary>
    public bool AllowLocalPaths { get; set; }

    /// <summary>Traces started per client address per hour.</summary>
    public int TracesPerHourPerClient { get; set; } = 12;

    /// <summary>Clones running against one host at once. One by default: a large repository is a long download, and two at a time is twice the load on its host.</summary>
    public int MaxClonesPerHost { get; set; } = 1;

    /// <summary>
    /// A public repository whose branches and tags have not moved since its last report gets that report again,
    /// instead of a second clone, for this many hours. 0 always traces again.
    /// </summary>
    public int ReuseUnchangedHours { get; set; } = 24;

    /// <summary>List recent reports of public repositories on the home page. Off by default: a report link is otherwise known only to whoever ran the trace.</summary>
    public bool ListPublicReports { get; set; }

    /// <summary>
    /// Record each step of a sign-in (what the access token carried, what the sign-in gate decided) to the log and to
    /// <c>{DataPath}/logs/signin-trace-*.log</c>. For finding out why a sign-in is refused; no token is ever recorded.
    /// </summary>
    public bool SignInTrace { get; set; }
}

/// <summary>How a visitor can approve this host on GitHub without creating a token.</summary>
public enum ApprovalKind
{
    None,       // no OAuth app is configured: a token is the only way
    Device,     // a code typed on github.com (no client secret, no callback)
    Redirect,   // one click: GitHub asks, and sends the visitor back
}

/// <summary>The "GitHub" configuration section.</summary>
public sealed class GitHubOptions
{
    /// <summary>Client id of the GitHub OAuth app. Public: it appears in every approval link.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>
    /// Client secret of the GitHub OAuth app. With it (and a client id) "Authorize with GitHub" is one click and a
    /// redirect back. A secret: it is empty in appsettings.json and set per machine, like <c>ark_oauth_client:ClientSecret</c>.
    /// </summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>
    /// Client id of a GitHub OAuth app with the device flow enabled. Set, it offers the approval by a typed code
    /// wherever the redirect is not configured, and stands in for <see cref="ClientId"/> when that is empty.
    /// </summary>
    public string DeviceFlowClientId { get; set; } = "";

    /// <summary>Optional token for the host's own metadata calls on public repositories (raises the API rate limit). Never used to read a repository a visitor could not read.</summary>
    public string ApiToken { get; set; } = "";

    public string ApiBase { get; set; } = "https://api.github.com";
    public string WebBase { get; set; } = "https://github.com";

    /// <summary>The OAuth app's client id, under either name.</summary>
    public string OAuthClientId => (string.IsNullOrWhiteSpace(ClientId) ? DeviceFlowClientId : ClientId).Trim();

    public bool RedirectFlow => OAuthClientId.Length > 0 && !string.IsNullOrWhiteSpace(ClientSecret);
    public bool DeviceFlow => !string.IsNullOrWhiteSpace(DeviceFlowClientId);

    /// <summary>The approval the access panel offers: the redirect where it is configured, the typed code otherwise.</summary>
    public ApprovalKind Approval => RedirectFlow ? ApprovalKind.Redirect : DeviceFlow ? ApprovalKind.Device : ApprovalKind.None;
}
