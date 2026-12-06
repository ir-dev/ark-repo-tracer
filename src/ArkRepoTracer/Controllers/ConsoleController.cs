using System.Security.Claims;
using Ark.oAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ArkRepoTracer.Controllers;

public sealed record ConsoleViewModel(string Name, string? Email, string Subject, IReadOnlyList<string> Claims);

/// <summary>The signed-in screen. Reachable only through the Ark identity server; [Authorize] sends anyone else to sign in.</summary>
[Authorize]
public sealed class ConsoleController : Controller
{
    /// <summary>
    /// Needs <see cref="ArkAccess.Admin"/>. The sign-in gate (<see cref="ArkAccess.Configure"/>) already refuses an account
    /// without it; this holds the page shut on its own if that gate is ever loosened.
    /// </summary>
    [HttpGet("/console")]
    [Authorize(Roles = ArkAccess.Admin)]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Index()
    {
        var u = User;
        var name = u.FindFirst("name")?.Value ?? u.Identity?.Name ?? "Signed-in user";
        // The Ark client projects ark_claims onto its own role type ("role" unless configured), not
        // ClaimTypes.Role, so read whichever type the identity says its roles are.
        var roleType = (u.Identity as ClaimsIdentity)?.RoleClaimType ?? ClaimTypes.Role;
        var claims = u.FindAll(roleType).Select(c => c.Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        return View(new ConsoleViewModel(name, u.FindFirst("email")?.Value, u.FindFirst("sub")?.Value ?? "", claims));
    }

    [HttpGet("/console/signout")]
    public Task SignOutAsync() => HttpContext.ArkSignOutEverywhereAsync("/");
}
