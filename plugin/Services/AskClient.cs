using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>An answer meant for the browser. The problem, when there is one, is only for administrators.</summary>
public record AskReply(int Status, string Json, AskProblem? Problem = null);

/// <summary>The link with Ask is broken: the message is for everybody, the problem for the administrator.</summary>
public sealed class AskException(int status, string message, AskProblem? problem = null) : Exception(message)
{
    public int Status { get; } = status;

    public AskProblem? Problem { get; } = problem;
}

/// <summary>
/// Talks to the Ask server on behalf of a Jellyfin user. Ask is given the user's own Jellyfin token, has Jellyfin
/// confirm who it belongs to, and opens a short session for that person: nobody signs in twice, and nobody can act
/// for someone else.
/// </summary>
public class AskClient
{
    public const string HttpClientName = "AskFin";

    private const string Unavailable = "Le serveur de demandes ne répond pas pour le moment. Réessaie dans un instant.";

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

    private sealed record Session(string Cookie, DateTime ExpiresUtc, string BaseUrl, Uri Root);

    public static AskReply Error(int status, string message) =>
        new(status, JsonSerializer.Serialize(new { error = message }));

    /// <summary>The "error" of a JSON answer, or null.</summary>
    public static string? ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e)
                && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AskReply Broken(int status, string message, AskProblem? problem) =>
        new(status, JsonSerializer.Serialize(new { error = message, panne = true }), problem);

    public async Task<AskReply> SendAsync(
        Guid userId, string token, string method, string path, string query, string? body, CancellationToken ct)
    {
        var root = AskAddress.ParseBase(Plugin.Instance?.Configuration.AskUrl);
        if (root == null)
        {
            return Broken(503, "Les demandes ne sont pas encore ouvertes : l'administrateur doit d'abord relier AskFin à Ask.",
                new(AskProblem.Address, "Il manque l'adresse d'Ask", "AskFin ne sait pas encore où envoyer les demandes.", "Mets l'adresse du site dans les réglages d'AskFin."));
        }

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var session = await GetSessionAsync(root, userId, token, ct).ConfigureAwait(false);
                using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(session.Root, path + query));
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

                    return Broken(502, Unavailable, AskProblem.FromStatus(root, response));
                }

                if (response.Content.Headers.ContentType?.MediaType != "application/json")
                {
                    return Broken(status >= 400 ? status : 502, Unavailable, AskProblem.FromStatus(root, response));
                }

                return new AskReply(status, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
        }
        catch (AskException ex)
        {
            return Broken(ex.Status, ex.Message, ex.Problem);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("AskFin: {Url} does not answer ({Error})", root, ex.Message);
            return Broken(502, Unavailable, AskProblem.From(ex, root));
        }
    }

    public const string SeerrCookie = "connect.sid";

    /// <summary>An error in the form the Overseerr apps read.</summary>
    public static AskReply SeerrError(int status, string message) =>
        new(status, JsonSerializer.Serialize(new { status, message, error = message }));

    /// <summary>Relays a call of an Overseerr app, with the session it holds. Returns the session cookies to hand back.</summary>
    public async Task<(AskReply Reply, string[] Cookies)> RelaySeerrAsync(
        string method, string path, string query, string? body, string? session, CancellationToken ct)
    {
        var root = AskAddress.ParseBase(Plugin.Instance?.Configuration.AskUrl);
        if (root == null)
        {
            return (SeerrError(503, "L'administrateur doit d'abord relier AskFin à Ask."), []);
        }

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(root, "api/v1/" + path + query));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(session))
            {
                request.Headers.TryAddWithoutValidation("Cookie", SeerrCookie + "=" + Uri.EscapeDataString(session));
            }

            if (method != "GET")
            {
                request.Content = new StringContent(string.IsNullOrEmpty(body) ? "{}" : body, null, "application/json");
            }

            using var response = await _factory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var values)
                ? values.Where(v => v.StartsWith(SeerrCookie + "=", StringComparison.Ordinal)).ToArray()
                : [];
            if (status == 204)
            {
                return (new AskReply(status, string.Empty), cookies);
            }

            if (response.Content.Headers.ContentType?.MediaType != "application/json")
            {
                _logger.LogWarning("AskFin: {Url} has no Overseerr API (HTTP {Status}): Ask must be updated", root, status);
                return (SeerrError(502, "Le serveur de demandes ne parle pas encore aux applis : il faut le mettre à jour."), []);
            }

            return (new AskReply(status, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)), cookies);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("AskFin: {Url} does not answer ({Error})", root, ex.Message);
            return (SeerrError(502, Unavailable), []);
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

    /// <summary>Checks that Ask is at this address, without showing it any token. Returns the address it really answers at.</summary>
    public async Task<(Uri Root, AskProblem? Problem)> FindAsync(Uri root, CancellationToken ct)
    {
        const string Probe = "api/me";
        var client = _factory.CreateClient(HttpClientName);
        client.MaxResponseContentBufferSize = 1024 * 1024;
        for (var hop = 0; ; hop++)
        {
            using var response = await client.GetAsync(new Uri(root, Probe), ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;

            // http -> https on the same site: the address to keep is the one it leads to.
            if (status is >= 300 and < 400 && hop < 3 && response.Headers.Location is { } location)
            {
                var target = new Uri(new Uri(root, Probe), location);
                if (target.Host.Equals(root.Host, StringComparison.OrdinalIgnoreCase)
                    && target.AbsolutePath.EndsWith("/" + Probe, StringComparison.Ordinal)
                    && (target.Scheme == Uri.UriSchemeHttps || target.Scheme == root.Scheme))
                {
                    root = new Uri(target.GetLeftPart(UriPartial.Path)[..^Probe.Length]);
                    continue;
                }
            }

            // To a stranger, Ask says: 401, {"error": "Session expirée."}
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (status == 401 && ErrorOf(body)?.StartsWith("Session", StringComparison.Ordinal) == true)
            {
                return (root, null);
            }

            if (status < 500 && await IsJellyfinAsync(client, root, ct).ConfigureAwait(false))
            {
                return (root, AskProblem.IsJellyfin(root));
            }

            return (root, AskProblem.FromStatus(root, response));
        }
    }

    private static async Task<bool> IsJellyfinAsync(HttpClient client, Uri root, CancellationToken ct)
    {
        try
        {
            var body = await client.GetStringAsync(new Uri(root, "System/Info/Public"), ct).ConfigureAwait(false);
            return body.Contains("Jellyfin Server", StringComparison.Ordinal);
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    /// <summary>Opens a session apart from the others and returns what Ask knows of its owner.</summary>
    public async Task<JsonElement> WhoAmIAsync(Uri root, string token, CancellationToken ct)
    {
        var (cookie, _) = await SignInAsync(root, token, ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, "api/me"));
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await _factory.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new AskException(502, Unavailable, CookieLost(root, $"HTTP {(int)response.StatusCode} — api/me"));
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new AskException(502, Unavailable, AskProblem.NotAsk(root, ex.Message));
        }
    }

    private static AskProblem CookieLost(Uri root, string technical) => new(AskProblem.Account, "Ta session dans Ask ne tient pas",
        "Ask t'a reconnu, puis il a oublié ta session aussitôt.",
        root.Scheme == Uri.UriSchemeHttp
            ? "Si Ask n'accepte que le https, utilise son adresse https://. Sinon, vérifie que sa clé FLASK_SECRET_KEY est fixe."
            : "Vérifie que la clé FLASK_SECRET_KEY d'Ask est fixe, et qu'aucun cache ne garde « /api/ ».",
        technical);

    private async Task<Session> OpenSessionAsync(Uri root, string key, Guid userId, string token, CancellationToken ct)
    {
        // The saved address may no longer lead to Ask: the token is not for whoever answers there now.
        (root, var problem) = await FindAsync(root, ct).ConfigureAwait(false);
        if (problem != null)
        {
            throw new AskException(502, Unavailable, problem);
        }

        var (cookie, lifetime) = await SignInAsync(root, token, ct).ConfigureAwait(false);
        var session = new Session(cookie, DateTime.UtcNow + lifetime - RenewBefore, key, root);
        _sessions[userId] = session;
        return session;
    }

    private async Task<(string Cookie, TimeSpan Lifetime)> SignInAsync(Uri root, string token, CancellationToken ct)
    {
        // Text rather than JsonContent: it has a length, which every server in front of Ask understands.
        using var content = new StringContent(JsonSerializer.Serialize(new { token }), null, "application/json");
        using var response = await _factory.CreateClient(HttpClientName)
            .PostAsync(new Uri(root, "api/askfin/session"), content, ct).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Ask always answers this route in JSON: anything else was said by a server in front of it, or by an older Ask.
            var said = ErrorOf(body);
            var problem = said != null || status is 404 or 405 or 500
                ? AskProblem.FromSession(response.StatusCode, said != null, $"HTTP {status} — api/askfin/session" + (said == null ? string.Empty : " : " + said))
                : AskProblem.FromStatus(root, response);
            throw status == 403 && said != null
                ? new AskException(403, "Ton compte est désactivé dans Ask.", problem)
                : new AskException(502, status == 401 && said != null ? "Ask n'a pas reconnu ton compte Jellyfin." : Unavailable, problem);
        }

        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join("; ", values.Select(v => v.Split(';', 2)[0]))
            : string.Empty;
        var lifetime = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("expire_s", out var s))
            {
                s.TryGetInt32(out lifetime);
            }
        }
        catch (JsonException)
        {
            // Not Ask: said just below.
        }

        return cookie.Length > 0 && lifetime > 0
            ? (cookie, TimeSpan.FromSeconds(lifetime))
            : throw new AskException(502, Unavailable, AskProblem.NotAsk(root, $"HTTP {status} — api/askfin/session"));
    }
}
