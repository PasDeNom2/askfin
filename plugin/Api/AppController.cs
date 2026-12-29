using System.Security.Claims;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.AskFin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AskFin.Api;

/// <summary>
/// The tab, described for the applications that draw their own interface (see docs/APPS.md). They only know how to
/// draw blocks: what the tab holds is decided here, so it can change without updating any application.
/// </summary>
[ApiController]
[Route("AskFin/App")]
[Authorize]
public class AppController : ControllerBase
{
    private readonly AppPages _pages;

    public AppController(AppPages pages)
    {
        _pages = pages;
    }

    [HttpGet]
    public ActionResult Describe() => Json(AppPages.Describe());

    [HttpGet("Page/{**page}")]
    public async Task<ActionResult> Page([FromRoute] string? page, CancellationToken ct)
        => Json(await _pages.PageAsync(Person(), page ?? string.Empty, name => Request.Query[name].ToString(), ct).ConfigureAwait(false));

    [HttpGet("News")]
    public async Task<ActionResult> News(CancellationToken ct)
        => Json(await _pages.NewsAsync(Person(), ct).ConfigureAwait(false));

    [HttpPost("Options/{**source}")]
    [RequestSizeLimit(64 * 1024)]
    public async Task<ActionResult> Options([FromRoute] string? source, [FromBody] JsonObject? values, CancellationToken ct)
        => Json(await _pages.OptionsAsync(Person(), source ?? string.Empty, values ?? [], ct).ConfigureAwait(false));

    [HttpPost("Do/{**name}")]
    [RequestSizeLimit(64 * 1024)]
    public async Task<ActionResult> Do([FromRoute] string? name, [FromBody] JsonObject? values, CancellationToken ct)
        => Json(await _pages.DoAsync(Person(), name ?? string.Empty, values ?? [], ct).ConfigureAwait(false));

    private AppPerson Person() => new(
        Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) ? id : Guid.Empty,
        User.FindFirstValue("Jellyfin-Token") ?? string.Empty,
        User.IsInRole("Administrator"));

    private ContentResult Json(JsonObject answer)
    {
        Response.Headers.CacheControl = "no-store";
        return Content(answer.ToJsonString(), "application/json; charset=utf-8");
    }
}
