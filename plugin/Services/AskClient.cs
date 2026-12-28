using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>An answer meant for the browser.</summary>
public record AskReply(int Status, string Json);

/// <summary>
/// Talks to the Ask server on behalf of a Jellyfin user. Ask is given the user's own Jellyfin token, has Jellyfin
/// confirm who it belongs to, and opens a short session for that person: nobody signs in twice, and nobody can act
/// for someone else.
/// </summary>
public class AskClient
{
    public const string HttpClientName = "AskFin";

    private static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(60);

    private readonly IHttpClientFactory _factory;
    private readonly ILogger<AskClient> _logger;
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    private readonly SemaphoreSlim _opening = new(1, 1);

    public AskClient(IHttpClientFactory factory, ILogger<AskClient> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    private sealed record Session(string Cookie, DateTime ExpiresUtc, string BaseUrl);

    private sealed class AskException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    public static AskReply Error(int status, string message) =>
        new(status, JsonSerializer.Serialize(new { error = message }));

    public static Uri? ParseBase(string? url) =>
        Uri.TryCreate((url ?? string.Empty).Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;

    public async Task<AskReply> SendAsync(
        Guid userId, string token, string method, string path, string query, string? body, CancellationToken ct)
    {
        var root = ParseBase(Plugin.Instance?.Configuration.AskUrl);
        if (root == null)
        {
            return Error(503, "AskFin n'est pas encore relié à Ask : l'administrateur doit renseigner l'adresse dans les réglages du greffon.");
        }

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var session = await GetSessionAsync(root, userId, token, ct).ConfigureAwait(false);
                using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(root, path + query));
                request.Headers.TryAddWithoutValidation("Cookie", session.Cookie);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (method != "GET")
                {
                    request.Content = new StringContent(string.IsNullOrEmpty(body) ? "{}" : body, null, "application/json");
                }

                using var response = await _factory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
                var status = (int)response.StatusCode;

                // Pages of Ask answer an expired session with a redirection to its sign-in page.
                if (status == 401 || (status >= 300 && status < 400))
                {
                    _sessions.TryRemove(userId, out _);
                    if (attempt == 0)
                    {
                        continue;
                    }

                    return Error(502, "Ask n'a pas reconnu ton compte.");
                }

                if (response.Content.Headers.ContentType?.MediaType != "application/json")
                {
                    return Error(status >= 400 ? status : 502, "Ask a répondu quelque chose d'inattendu.");
                }

                return new AskReply(status, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
        }
        catch (AskException ex)
        {
            return Error(ex.Status, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("AskFin: {Url} does not answer ({Error})", root, ex.Message);
            return Error(502, "Le serveur de demandes ne répond pas pour le moment. Réessaie dans un instant.");
        }
    }

    private async Task<Session> GetSessionAsync(Uri root, Guid userId, string token, CancellationToken ct)
    {
        var key = root.ToString();
        if (_sessions.TryGetValue(userId, out var known) && known.BaseUrl == key && known.ExpiresUtc > DateTime.UtcNow)
        {
            return known;
        }

        // The tab sends several calls at once: the first opens the session, the others use it.
        await _opening.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _sessions.TryGetValue(userId, out known) && known.BaseUrl == key && known.ExpiresUtc > DateTime.UtcNow
                ? known
                : await OpenSessionAsync(root, key, userId, token, ct).ConfigureAwait(false);
        }
        finally
        {
            _opening.Release();
        }
    }

    private async Task<Session> OpenSessionAsync(Uri root, string key, Guid userId, string token, CancellationToken ct)
    {
        using var response = await _factory.CreateClient(HttpClientName)
            .PostAsJsonAsync(new Uri(root, "api/askfin/session"), new { token }, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw response.StatusCode switch
            {
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed =>
                    new AskException(502, "Ce serveur Ask est trop ancien pour AskFin : il faut le mettre à jour."),
                HttpStatusCode.Forbidden => new AskException(403, "Ton compte est désactivé dans Ask."),
                HttpStatusCode.Unauthorized =>
                    new AskException(502, "Ask n'a pas reconnu ton compte : il doit être relié à ce serveur Jellyfin."),
                _ => new AskException(502, "Ask n'a pas pu ouvrir ta session.")
            };
        }

        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join("; ", values.Select(v => v.Split(';', 2)[0]))
            : string.Empty;
        if (cookie.Length == 0)
        {
            throw new AskException(502, "L'adresse d'Ask ne mène pas à un serveur Ask.");
        }

        var lifetime = TimeSpan.FromSeconds(600);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)))
        {
            if (doc.RootElement.TryGetProperty("expire_s", out var s) && s.TryGetInt32(out var seconds))
            {
                lifetime = TimeSpan.FromSeconds(seconds);
            }
        }

        var session = new Session(cookie, DateTime.UtcNow + lifetime - RenewBefore, key);
        _sessions[userId] = session;
        return session;
    }
}
