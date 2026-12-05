using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Mvc;

namespace ArkRepoTracer.Controllers;

public sealed record HomeViewModel(List<ReportCard> Recent, bool DeviceFlow, int RetainDays, string? Prefill);

public sealed record ErrorViewModel(int Status, string Title, string Message);

public sealed class HomeController : Controller
{
    private readonly ReportStore _store;
    private readonly GitHubDeviceFlow _device;

    public HomeController(ReportStore store, GitHubDeviceFlow device)
    {
        _store = store;
        _device = device;
    }

    [HttpGet("/")]
    public IActionResult Index(string? repo) =>
        View(new HomeViewModel(_store.RecentPublic(8), _device.Enabled, _store.RetainDays, repo is { Length: <= 2000 } ? repo : null));

    /// <summary>The rule book behind the AI contribution section, rendered straight from AiContributionService.</summary>
    [HttpGet("/method/ai")]
    public IActionResult AiMethod() => View();

    [Route("/error/{status:int?}")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error(int? status)
    {
        var code = status ?? (Response.StatusCode >= 400 ? Response.StatusCode : 500);
        var (title, message) = code switch
        {
            404 => ("Nothing here", "That page or report does not exist. Reports are removed after a while; trace the repository again to get a fresh one."),
            429 => ("Slow down a little", "Too many traces were started from your address. Try again in a while."),
            400 => ("That request was not understood", "Reload the page and try again."),
            _ => ("Something went wrong", "The error was logged. Nothing from your repository was kept."),
        };
        Response.StatusCode = code;
        return View(new ErrorViewModel(code, title, message));
    }
}
