using System.Globalization;
using System.Threading.RateLimiting;
using Ark.oAuth;
using ArkRepoTracer;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

// Reports are written one way everywhere: 119,612, never a host locale's grouping or month names.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

// Settings for this machine only (a GitHub client id, a data path). The file is git-ignored.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

builder.Services.Configure<TracerOptions>(builder.Configuration.GetSection("Tracer"));
builder.Services.Configure<GitHubOptions>(builder.Configuration.GetSection("GitHub"));

// Only an account holding ark_repo_tracer.admin may sign in at all; anyone else is refused at the callback.
builder.Services.AddArkOidcClient(builder.Configuration, ArkAccess.Configure);
// ark_oauth_client:ResponseMode = form_post: the sign-in comes back in a POST body, because the host's
// firewall refuses a callback URL that carries the identity server's address (see ArkAccess).
builder.Services.AddArkResponseMode(builder.Configuration);
// Tracer:SignInTrace records what each sign-in's access token carried and what the gate decided (App_Data/logs).
if (builder.Configuration.GetValue("Tracer:SignInTrace", false)) builder.Services.AddSignInTrace();
builder.Services.AddControllersWithViews();
builder.Services.AddMemoryCache();
builder.Services.AddAntiforgery(o =>
{
    o.HeaderName = "X-CSRF-TOKEN";
    o.Cookie.Name = "ark-rt-csrf";
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.HttpOnly = true;
});

// Outbound HTTP never follows redirects on its own: a repository host must not be able to steer this host elsewhere.
static SocketsHttpHandler Handler() => new()
{
    AllowAutoRedirect = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    ConnectTimeout = TimeSpan.FromSeconds(10),
};
// Nor does it log what it asks: an address can name an account, a private repository or a package, and plan and
// usage are never written down. Removed here, so no settings file can turn the request log back on.
builder.Services.AddHttpClient<ProviderClient>().ConfigurePrimaryHttpMessageHandler(Handler).RemoveAllLoggers();
builder.Services.AddHttpClient<GitHubDeviceFlow>().ConfigurePrimaryHttpMessageHandler(Handler).RemoveAllLoggers();
builder.Services.AddHttpClient<GitHubWebFlow>().ConfigurePrimaryHttpMessageHandler(Handler).RemoveAllLoggers();
builder.Services.AddHttpClient<GitHubTokenRevoker>().ConfigurePrimaryHttpMessageHandler(Handler).RemoveAllLoggers();

builder.Services.AddSingleton<WorkspaceManager>();
builder.Services.AddSingleton<HostGate>();
builder.Services.AddSingleton<GitRunner>();
builder.Services.AddSingleton(sp => new RepoReferenceParser(sp.GetRequiredService<IOptions<TracerOptions>>().Value.AllowLocalPaths));
builder.Services.AddSingleton<ReportStore>();
builder.Services.AddSingleton<TraceRegistry>();
builder.Services.AddSingleton<FixPromptService>();
builder.Services.AddSingleton<BadgeRenderer>();
builder.Services.AddSingleton<TraceCoordinator>();
builder.Services.AddSingleton<GitHubGrants>();
builder.Services.AddSingleton<UsageLooks>();
builder.Services.AddSingleton<UsageLookRunner>();
// The usage lexicon: read from the assembly and checked once. A broken one logs a warning and leaves the findings out.
builder.Services.AddSingleton<UsageLexicon>();
// The steps a trace and a look share, before the road forks (IntakeController).
builder.Services.AddTransient<RepoIntake>();
builder.Services.AddTransient<PlanUsageService>();
builder.Services.AddTransient<AccessProbeService>();
builder.Services.AddTransient<TraceEngine>();
builder.Services.AddHostedService<TraceWorker>();

// Access checks call out to other hosts: a per-client budget keeps one visitor from using this host as a prober.
// (The hourly budget on traces themselves is kept by the TraceCoordinator.)
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("probe", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(5), QueueLimit = 0 }));
});

// Behind a reverse proxy, the client address and scheme come from the forwarded headers of the one proxy in front.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    // Turning Tracer:TrustForwardedHeaders on is the statement that a proxy is in front; its address is not known
    // in advance on most platforms, so the last hop is believed whichever address it has.
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

// Read and check the usage lexicon now, so a broken file says so when the host starts, not on a visitor's page.
app.Services.GetRequiredService<UsageLexicon>();

if (app.Configuration.GetValue("Tracer:TrustForwardedHeaders", false)) app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error");
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/error/{0}");

app.Use(async (context, next) =>
{
    var h = context.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    // Report links are capabilities: never let one leak to another site in a Referer header.
    h["Referrer-Policy"] = "no-referrer";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    h["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    await next();
});

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();

app.Run();

public partial class Program;
