using Ark.oAuth;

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
}
