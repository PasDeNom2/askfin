using System.IO;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>
/// Adds the AskFin script to the web client's index page, on the fly: no file of Jellyfin is modified, so nothing
/// has to be redone after a Jellyfin update and nothing is left behind when the plugin is removed.
/// </summary>
public class WebInjection : IStartupFilter
{
    private readonly ILogger<WebInjection> _logger;

    public WebInjection(ILogger<WebInjection> logger)
    {
        _logger = logger;
    }

    /// <summary>Script tag; relative to /web/, so it follows Jellyfin's base URL.</summary>
    public static string Tag => $"<script defer src=\"../AskFin/client.js?v={UpdateService.CurrentVersion}\"></script>";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    public static bool IsIndex(string? path) =>
        path != null
        && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));

    public static string Inject(string html)
    {
        if (html.Contains("/AskFin/client.js", StringComparison.Ordinal))
        {
            return html;
        }

        var at = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return at < 0 ? html : html.Insert(at, Tag);
    }

    private async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method)
            || !IsIndex(request.Path.Value)
            || Plugin.Instance?.Configuration.TabEnabled != true)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        // A plain, complete page is needed: no compression, no "not modified", no range.
        request.Headers.Remove(HeaderNames.AcceptEncoding);
        request.Headers.Remove(HeaderNames.IfNoneMatch);
        request.Headers.Remove(HeaderNames.IfModifiedSince);
        request.Headers.Remove(HeaderNames.Range);

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        var response = context.Response;
        if (response.StatusCode == StatusCodes.Status200OK
            && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true
            && !response.Headers.ContainsKey(HeaderNames.ContentEncoding)
            && !response.HasStarted)
        {
            try
            {
                bytes = Encoding.UTF8.GetBytes(Inject(Encoding.UTF8.GetString(bytes)));
                response.ContentLength = bytes.Length;
                response.Headers.Remove(HeaderNames.ETag);
                response.Headers.Remove(HeaderNames.LastModified);
                response.Headers.CacheControl = "no-cache";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AskFin could not add its tab to the web client");
            }
        }

        if (bytes.Length > 0)
        {
            await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
