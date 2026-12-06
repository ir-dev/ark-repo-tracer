using Ark.oAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace ArkRepoTracer;

/// <summary>
/// The Ark claims this application acts on. They are granted on the Ark identity server under
/// Access mapping (user + client <c>ark_repo_tracer</c> + claim), arrive in the access token as
/// <c>ark_claims</c>, and the Ark client projects them onto the principal as roles.
/// </summary>
public static class ArkAccess
{
    /// <summary>
    /// Signs in to ARK Repo Tracer and opens the console. An account without it is refused at the
    /// sign-in callback, before any cookie is written, and lands on the account-switch page.
    /// </summary>
    public const string Admin = "ark_repo_tracer.admin";

    /// <summary>
    /// The sign-in gate, applied over the bound <c>ark_oauth_client</c> section. It lives in code
    /// rather than appsettings so a deploy setting cannot loosen it, and so it is the same value
    /// the console's <c>[Authorize]</c> checks.
    /// </summary>
    public static void Configure(ArkClientOptions o)
    {
        o.Config.AccountSwitch.RequireArkClaims = true;
        o.Config.AccountSwitch.RequiredClaims = [Admin];
    }

    /// <summary>
    /// Applies <c>ark_oauth_client:ResponseMode</c>. Call after <c>AddArkOidcClient</c>.
    ///
    /// With <c>form_post</c> the identity server hands the sign-in back in the body of a POST to
    /// <c>/signin-oidc</c>, not in its query string. The answer always names the server that gave
    /// it (<c>iss=https://…</c>, RFC 9207), and the firewall in front of this host refuses any query
    /// string that links to another site: the callback got a 403 from the web server and never
    /// reached this application, on every sign-in, while the same build worked on localhost.
    ///
    /// Ark.oAuth.Client 2.4.9 always asks for <c>query</c>. The release after it reads the same
    /// setting itself, and this method can then be removed.
    /// </summary>
    public static IServiceCollection AddArkResponseMode(this IServiceCollection services, IConfiguration configuration)
    {
        var mode = configuration["ark_oauth_client:ResponseMode"]?.Trim();
        if (string.Equals(mode, OpenIdConnectResponseMode.FormPost, StringComparison.OrdinalIgnoreCase))
            services.PostConfigure<OpenIdConnectOptions>(ArkOidcClient.OidcScheme,
                o => o.ResponseMode = OpenIdConnectResponseMode.FormPost);
        return services;
    }
}
