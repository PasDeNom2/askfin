using System.IO;
using System.Security.Claims;
using System.Text;
using Jellyfin.Plugin.AskFin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AskFin.Api;

[ApiController]
[Route("AskFin")]
public class AskFinController : ControllerBase
{
    private const int MaxBody = 64 * 1024;

    private readonly AskClient _ask;
    private readonly UpdateService _updates;

    public AskFinController(AskClient ask, UpdateService updates)
    {
        _ask = ask;
        _updates = updates;
    }

    [HttpGet("client.js")]
    [AllowAnonymous]
    public ActionResult Script() => Asset("client.js", "text/javascript; charset=utf-8");

    [HttpGet("client.css")]
    [AllowAnonymous]
    public ActionResult Style() => Asset("client.css", "text/css; charset=utf-8");

    /// <summary>What the tab needs to draw itself.</summary>
    [HttpGet("Tab")]
    [Authorize]
    public ActionResult Tab()
    {
        var cfg = Plugin.Instance!.Configuration;
        return Ok(new
        {
            name = string.IsNullOrWhiteSpace(cfg.TabName) ? "Demande" : cfg.TabName.Trim(),
            manageUrl = AskClient.ParseBase(cfg.AskPublicUrl)?.ToString() ?? string.Empty
        });
    }

    /// <summary>Relays one of the allowed calls to Ask, as the signed-in Jellyfin user.</summary>
    [Route("Ask/{**path}")]
    [AcceptVerbs("GET", "POST", "DELETE")]
    [Authorize]
    public async Task<ActionResult> Relay([FromRoute] string? path, CancellationToken ct)
    {
        path ??= string.Empty;
        if (!AskRoutes.IsAllowed(Request.Method, path))
        {
            return Reply(AskClient.Error(StatusCodes.Status404NotFound, "Action inconnue."));
        }

        // An API key is a server, not a person: there is nobody to request for.
        var token = User.FindFirstValue("Jellyfin-Token");
        if (!Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var userId) || userId == Guid.Empty || string.IsNullOrEmpty(token))
        {
            return Reply(AskClient.Error(StatusCodes.Status403Forbidden, "Il faut être connecté avec un compte Jellyfin."));
        }

        string? body = null;
        if (Request.Method != "GET")
        {
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await Request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxBody)
                {
                    return Reply(AskClient.Error(StatusCodes.Status413PayloadTooLarge, "Demande trop longue."));
                }
            }

            body = Encoding.UTF8.GetString(buffer.ToArray());
        }

        return Reply(await _ask.SendAsync(userId, token, Request.Method, path, Request.QueryString.Value ?? string.Empty, body, ct).ConfigureAwait(false));
    }

    [HttpGet("Update")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<UpdateInfo>> CheckUpdate([FromQuery] bool force = false, CancellationToken ct = default)
        => Ok(await _updates.CheckAsync(force, ct).ConfigureAwait(false));

    [HttpPost("Update")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<UpdateInfo>> InstallUpdate(CancellationToken ct)
        => Ok(await _updates.InstallAsync(ct).ConfigureAwait(false));

    private ContentResult Reply(AskReply reply)
    {
        Response.Headers.CacheControl = "no-store";
        return new ContentResult { StatusCode = reply.Status, Content = reply.Json, ContentType = "application/json; charset=utf-8" };
    }

    private ActionResult Asset(string name, string type)
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.AskFin.Web." + name);
        if (stream == null)
        {
            return NotFound();
        }

        // The address carries the plugin version: a new version is a new address.
        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, type);
    }
}
