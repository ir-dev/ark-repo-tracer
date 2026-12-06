using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ark.oAuth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Services;

/// <summary>
/// Records each step of a sign-in through the Ark identity server, so a refused one can be explained from
/// the record: what was asked for, what the access token carried, and what the sign-in gate and the
/// console decided. Turned on by <c>Tracer:SignInTrace</c>.
///
/// Each step goes to the log (category <see cref="Category"/>) and, one JSON line per step, to
/// <c>{DataPath}/logs/signin-trace-yyyyMMdd.log</c>, because this site's host keeps no stdout log.
/// The steps of one sign-in share a <c>trace</c> id, carried through the round trip to the identity server
/// in the sign-in's own state.
///
/// It never records a token, a code or a secret. From the access token it keeps only the claims in
/// <see cref="TokenFields"/>, read off the payload; a payload without its signature is not a credential.
/// </summary>
public sealed class SignInTrace
{
    public const string Category = "ArkRepoTracer.SignInTrace";

    /// <summary>The access-token claims that explain an access decision. Nothing else in the payload is kept.</summary>
    internal static readonly string[] TokenFields = ["iss", "aud", "sub", "client_id", "scope", "ark_claims", "iat", "exp"];

    private const string TraceItem = "ark_rt.trace";
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const int KeepDays = 14;

    private readonly ILogger _log;
    private readonly string _folder;
    private readonly Lock _gate = new();
    private string? _prunedFor;

    public SignInTrace(ILoggerFactory loggers, IOptions<TracerOptions> options, IWebHostEnvironment env)
    {
        _log = loggers.CreateLogger(Category);
        _folder = Path.Combine(options.Value.DataRoot(env.ContentRootPath), "logs");
    }

    /// <summary>Hooks the trace onto the Ark client's own events, after them, so it changes nothing they decide.</summary>
    internal void Attach(OpenIdConnectEvents e)
    {
        var redirect = e.OnRedirectToIdentityProvider;
        e.OnRedirectToIdentityProvider = async ctx =>
        {
            await redirect(ctx);
            var id = Guid.NewGuid().ToString("N")[..12];
            ctx.Properties.Items[TraceItem] = id;
            Write(ctx.HttpContext, id, "challenge", new()
            {
                ["client_id"] = ctx.ProtocolMessage.ClientId,
                ["redirect_uri"] = ctx.ProtocolMessage.RedirectUri,
                ["scope"] = ctx.ProtocolMessage.Scope,
                ["prompt"] = ctx.ProtocolMessage.Prompt,
                ["return_url"] = ctx.Properties.RedirectUri,
            });
        };

        var code = e.OnAuthorizationCodeReceived;
        e.OnAuthorizationCodeReceived = async ctx =>
        {
            await code(ctx);
            Write(ctx.HttpContext, TraceId(ctx.Properties), "callback", new()
            {
                ["code_received"] = !string.IsNullOrEmpty(ctx.ProtocolMessage?.Code),
                ["iss"] = ctx.ProtocolMessage?.GetParameter("iss"),
                ["redirect_uri"] = ctx.TokenEndpointRequest?.RedirectUri,
            });
        };

        var tokens = e.OnTokenResponseReceived;
        e.OnTokenResponseReceived = async ctx =>
        {
            await tokens(ctx);
            var response = ctx.TokenEndpointResponse;
            Write(ctx.HttpContext, TraceId(ctx.Properties), "token", new()
            {
                ["token_type"] = response?.TokenType,
                ["access_token"] = ReadAccessToken(response?.AccessToken),
                ["refresh_token_issued"] = !string.IsNullOrEmpty(response?.RefreshToken),
                ["id_token_issued"] = !string.IsNullOrEmpty(response?.IdToken),
            });
        };

        var validated = e.OnTokenValidated;
        e.OnTokenValidated = async ctx =>
        {
            await validated(ctx);
            Write(ctx.HttpContext, TraceId(ctx.Properties), "validated", new()
            {
                ["sub"] = ctx.Principal?.FindFirst("sub")?.Value,
                ["roles"] = Roles(ctx.Principal),
                ["failed"] = ctx.Result?.Failure?.Message,
            });
        };

        var ticket = e.OnTicketReceived;
        e.OnTicketReceived = async ctx =>
        {
            await ticket(ctx);
            var config = ctx.HttpContext.RequestServices.GetService<ArkAuthConfig>()?.AccountSwitch;
            var refused = ctx.Result?.Handled == true;
            Write(ctx.HttpContext, TraceId(ctx.Properties), "decision", new()
            {
                ["outcome"] = refused ? "refused at the callback: no session written" : "signed in: session cookie written",
                ["require_ark_claims"] = config?.RequireArkClaims,
                ["required_claims"] = config?.RequiredClaims,
                ["ark_claims_seen"] = ClaimsOf(ctx.Properties?.GetTokenValue("access_token")),
                ["sub"] = ctx.Principal?.FindFirst("sub")?.Value,
                ["sent_to"] = refused ? ctx.Response.Headers.Location.ToString() : ctx.ReturnUri,
            }, refused);
        };

        var remote = e.OnRemoteFailure;
        e.OnRemoteFailure = async ctx =>
        {
            Write(ctx.HttpContext, TraceId(ctx.Properties), "failure", new()
            {
                ["error"] = ctx.Failure?.GetType().Name,
                ["message"] = ctx.Failure?.Message,
                ["inner"] = ctx.Failure?.InnerException?.Message,
            }, warn: true);
            await remote(ctx);
        };

        var failed = e.OnAuthenticationFailed;
        e.OnAuthenticationFailed = async ctx =>
        {
            Write(ctx.HttpContext, TraceId(ctx.Properties), "token_rejected", new()
            {
                ["error"] = ctx.Exception?.GetType().Name,
                ["message"] = ctx.Exception?.Message,
            }, warn: true);
            await failed(ctx);
        };
    }

    /// <summary>A signed-in user sent away from a page they lack the role for (the console's own check).</summary>
    internal void Attach(CookieAuthenticationEvents e)
    {
        var denied = e.OnRedirectToAccessDenied;
        e.OnRedirectToAccessDenied = async ctx =>
        {
            Write(ctx.HttpContext, null, "forbidden", new()
            {
                ["path"] = ctx.Request.Path.Value,
                ["sub"] = ctx.HttpContext.User.FindFirst("sub")?.Value,
                ["roles"] = Roles(ctx.HttpContext.User),
            }, warn: true);
            await denied(ctx);
        };
    }

    /// <summary>
    /// The claims of an access token that explain an access decision, read off its payload without
    /// validating it (the handler already has). Every other claim, the header and the signature are left out.
    /// </summary>
    internal static JsonObject ReadAccessToken(string? jwt)
    {
        if (string.IsNullOrEmpty(jwt)) return new JsonObject { ["present"] = false };
        var parts = jwt.Split('.');
        if (parts.Length < 2) return new JsonObject { ["present"] = true, ["format"] = "opaque (not a JWT)" };
        try
        {
            var header = JsonNode.Parse(Base64Url(parts[0])) as JsonObject;
            var payload = JsonNode.Parse(Base64Url(parts[1])) as JsonObject ?? new JsonObject();
            var kept = new JsonObject { ["present"] = true, ["typ"] = header?["typ"]?.DeepClone() };
            foreach (var field in TokenFields)
                kept[field] = payload.TryGetPropertyValue(field, out var value) ? value?.DeepClone() : null;
            // Said outright: a missing ark_claims and an empty one read the same in a list.
            kept["ark_claims_present"] = payload.ContainsKey("ark_claims");
            return kept;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return new JsonObject { ["present"] = true, ["format"] = "unreadable" };
        }
    }

    private static string Base64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(b));
    }

    private static List<string> ClaimsOf(string? jwt) =>
        ReadAccessToken(jwt)["ark_claims"] switch
        {
            JsonArray a => a.Select(n => n?.ToString() ?? "").ToList(),
            JsonValue v => [v.ToString()],
            _ => [],
        };

    private static List<string> Roles(ClaimsPrincipal? user)
    {
        if (user?.Identity is not ClaimsIdentity id) return [];
        return id.FindAll(id.RoleClaimType).Select(c => c.Value).ToList();
    }

    private static string? TraceId(AuthenticationProperties? p) =>
        p != null && p.Items.TryGetValue(TraceItem, out var id) ? id : null;

    private void Write(HttpContext http, string? trace, string step, Dictionary<string, object?> data, bool warn = false)
    {
        try
        {
            var line = new JsonObject
            {
                ["at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["trace"] = trace,
                ["step"] = step,
                ["host"] = http.Request.Host.Value,
            };
            foreach (var (key, value) in data)
                line[key] = value is JsonNode node ? node : JsonSerializer.SerializeToNode(value);
            var text = line.ToJsonString();

            _log.Log(warn ? LogLevel.Warning : LogLevel.Information, "sign-in {Step}: {Trace}", step, text);
            Append(text);
        }
        catch (Exception ex)
        {
            // A trace must never be the reason a sign-in fails.
            _log.LogDebug(ex, "sign-in trace could not be written");
        }
    }

    private void Append(string text)
    {
        var day = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var file = Path.Combine(_folder, $"signin-trace-{day}.log");
        lock (_gate)
        {
            Directory.CreateDirectory(_folder);
            if (_prunedFor != day) { Prune(); _prunedFor = day; }
            if (File.Exists(file) && new FileInfo(file).Length > MaxFileBytes) return;
            File.AppendAllText(file, text + Environment.NewLine);
        }
    }

    private void Prune()
    {
        var cutoff = DateTime.UtcNow.AddDays(-KeepDays);
        foreach (var old in Directory.EnumerateFiles(_folder, "signin-trace-*.log"))
            if (File.GetLastWriteTimeUtc(old) < cutoff) File.Delete(old);
    }
}

public static class SignInTraceExtensions
{
    /// <summary>Traces sign-ins through the Ark client. Call after <c>AddArkOidcClient</c>.</summary>
    public static IServiceCollection AddSignInTrace(this IServiceCollection services)
    {
        services.AddSingleton<SignInTrace>();
        services.AddOptions<OpenIdConnectOptions>(ArkOidcClient.OidcScheme)
            .PostConfigure<SignInTrace>((o, trace) => trace.Attach(o.Events));
        services.AddOptions<CookieAuthenticationOptions>(ArkOidcClient.CookieScheme)
            .PostConfigure<SignInTrace>((o, trace) => trace.Attach(o.Events));
        return services;
    }
}
