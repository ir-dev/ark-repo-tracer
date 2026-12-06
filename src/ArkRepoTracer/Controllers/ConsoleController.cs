using Ark.oAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ArkRepoTracer.Controllers;

public sealed record ConsoleViewModel(string Name, string? Email, string Subject, IReadOnlyList<string> Claims);

/// <summary>The signed-in screen. Reachable only through the Ark identity server; [Authorize] sends anyone else to sign in.</summary>
[Authorize]
public sealed class ConsoleController : Controller
{
    [HttpGet("/console")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Index()
    {
        var u = User;
        var name = u.FindFirst("name")?.Value ?? u.Identity?.Name ?? "Signed-in user";
        var claims = u.FindAll(System.Security.Claims.ClaimTypes.Role).Select(c => c.Value).OrderBy(x => x).ToList();
        return View(new ConsoleViewModel(name, u.FindFirst("email")?.Value, u.FindFirst("sub")?.Value ?? "", claims));
    }

    [HttpGet("/console/signout")]
    public Task SignOutAsync() => HttpContext.ArkSignOutEverywhereAsync("/");
}
