using System.Globalization;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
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
    private readonly AskTester _tester;
    private readonly UpdateService _updates;
    private readonly LibraryLookup _library;

    public AskFinController(AskClient ask, AskTester tester, UpdateService updates, LibraryLookup library)
    {
        _library = library;
        _tester = tester;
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
            manageUrl = ManageUrl(cfg)
        });
    }

    /// <summary>Among these TMDb ids, the titles the user can already watch in Jellyfin.</summary>
    [HttpGet("Library")]
    [Authorize]
    public ActionResult Library([FromQuery] string? movie, [FromQuery] string? tv)
    {
        var user = UserId();
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            movie = _library.Find(user, BaseItemKind.Movie, Ids(movie)),
            tv = _library.Find(user, BaseItemKind.Series, Ids(tv))
        });
    }

    /// <summary>The episodes of a series the user can already watch, counted by season.</summary>
    [HttpGet("Library/{tmdbId:int}/Seasons")]
    [Authorize]
    public ActionResult Seasons([FromRoute] int tmdbId)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(_library.Seasons(UserId(), tmdbId.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Tries an address without saving it, and explains what goes wrong.</summary>
    [HttpPost("Test")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<AskTestResult>> Test([FromBody] TestRequest request, CancellationToken ct)
    {
        var token = User.FindFirstValue("Jellyfin-Token");
        return UserId() == Guid.Empty || string.IsNullOrEmpty(token)
            ? Reply(NoAccount())
            : Ok(await _tester.TestAsync(request.Url, token, ct).ConfigureAwait(false));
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
        var userId = UserId();
        if (userId == Guid.Empty || string.IsNullOrEmpty(token))
        {
            return Reply(NoAccount());
        }

        string? body = null;
        if (Request.Method != "GET")
        {
            body = await ReadBodyAsync(Request, ct).ConfigureAwait(false);
            if (body == null)
            {
                return Reply(AskClient.Error(StatusCodes.Status413PayloadTooLarge, "Demande trop longue."));
            }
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

    /// <summary>The link to Ask for those who approve. An http address is a local one: it stays on the server.</summary>
    private static string ManageUrl(Configuration.PluginConfiguration cfg)
    {
        var url = AskAddress.ParseBase(cfg.AskPublicUrl);
        if (url == null && AskAddress.ParseBase(cfg.AskUrl) is { } ask && ask.Scheme == Uri.UriSchemeHttps)
        {
            url = ask;
        }

        return url?.ToString() ?? string.Empty;
    }

    /// <summary>The body as text, or null when it is longer than any request needs.</summary>
    internal static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBody)
            {
                return null;
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static AskReply NoAccount() =>
        AskClient.Error(StatusCodes.Status403Forbidden, "Il faut être connecté avec un compte Jellyfin.");

    private static string[] Ids(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Where(id => id.Length < 12 && id.All(char.IsAsciiDigit)).Distinct().Take(LibraryLookup.MaxIds).ToArray();

    private Guid UserId() => Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) ? id : Guid.Empty;

    private ContentResult Reply(AskReply reply)
    {
        if (reply.Problem is { } p && User.IsInRole("Administrator"))
        {
            reply = reply with { Json = JsonSerializer.Serialize(new { error = p.Title, panne = true, pourquoi = p.Why, solution = p.Fix }) };
        }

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

public record TestRequest(string? Url);
