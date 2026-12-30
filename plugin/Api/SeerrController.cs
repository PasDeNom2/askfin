using System.Text.RegularExpressions;
using Jellyfin.Plugin.AskFin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AskFin.Api;

/// <summary>
/// Makes the Jellyfin address answer like an Overseerr (Seerr) server, for the apps that can send requests to one.
/// Everything is relayed to the saved address and nowhere else. Anonymous for Jellyfin: the apps sign in to Ask
/// through this very API, and Ask checks the account and its rights on every call.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/v1")]
public class SeerrController(AskClient ask) : ControllerBase
{
    private static readonly Regex Safe = new("\\A[A-Za-z0-9_-]+(/[A-Za-z0-9_-]+)*\\z", RegexOptions.CultureInvariant);

    [Route("{**path}")]
    [AcceptVerbs("GET", "POST", "PUT", "DELETE")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<ActionResult> Relay([FromRoute] string? path, CancellationToken ct)
    {
        path = (path ?? string.Empty).TrimEnd('/');
        if (Plugin.Instance?.Configuration.SeerrEnabled != true || !Safe.IsMatch(path))
        {
            return Reply(AskClient.SeerrError(StatusCodes.Status404NotFound, "Fonction inconnue."));
        }

        // An app is not a web page: what another site's page sends in somebody's name is refused.
        if (Request.Method != "GET" && Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
        {
            return Reply(AskClient.SeerrError(StatusCodes.Status403Forbidden, "Requête refusée : elle vient d'un autre site."));
        }

        string? body = null;
        if (Request.Method != "GET" && (body = await AskFinController.ReadBodyAsync(Request, ct).ConfigureAwait(false)) == null)
        {
            return Reply(AskClient.SeerrError(StatusCodes.Status413PayloadTooLarge, "Demande trop longue."));
        }

        Request.Cookies.TryGetValue(AskClient.SeerrCookie, out var session);
        var (reply, cookies) = await ask.RelaySeerrAsync(
            Request.Method, path, Request.QueryString.Value ?? string.Empty, body, session, ct).ConfigureAwait(false);
        foreach (var cookie in cookies)
        {
            Response.Headers.Append("Set-Cookie", ForThisSite(cookie));
        }

        return Reply(reply);
    }

    /// <summary>The cookie of Ask, valid for the address the app knows: this one.</summary>
    private string ForThisSite(string cookie)
    {
        var parts = cookie.Split(';', StringSplitOptions.TrimEntries)
            .Where(p => !p.Equals("Secure", StringComparison.OrdinalIgnoreCase)
                && !p.StartsWith("Domain=", StringComparison.OrdinalIgnoreCase)
                && !p.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))
            .Append("Path=/");
        return string.Join("; ", Request.IsHttps ? parts.Append("Secure") : parts);
    }

    private ActionResult Reply(AskReply reply)
    {
        Response.Headers.CacheControl = "no-store";
        return reply.Json.Length == 0
            ? StatusCode(reply.Status)
            : new ContentResult { StatusCode = reply.Status, Content = reply.Json, ContentType = "application/json; charset=utf-8" };
    }
}
