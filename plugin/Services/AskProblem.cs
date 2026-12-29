using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>Why the link with Ask does not work, in words the administrator can act upon.</summary>
/// <param name="Step">Where it stops: address, server, ask or account.</param>
/// <param name="Title">What is wrong.</param>
/// <param name="Why">What was observed, and what it means.</param>
/// <param name="Fix">What to do about it.</param>
/// <param name="Technical">The raw error, for whoever wants it.</param>
public record AskProblem(string Step, string Title, string Why, string Fix, string Technical = "")
{
    public const string Address = "address";
    public const string Server = "server";
    public const string Ask = "ask";
    public const string Account = "account";

    private static readonly bool InContainer =
        File.Exists("/.dockerenv") || Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

    /// <summary>The server could not be reached, or not talked to.</summary>
    public static AskProblem From(Exception ex, Uri root)
    {
        var where = root.Host + ":" + root.Port;
        var technical = Flatten(ex);
        var socket = Find<SocketException>(ex);
        var kind = (ex as HttpRequestException)?.HttpRequestError;

        if (kind == HttpRequestError.NameResolutionError
            || socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            return new(Server, "Ce nom de site est introuvable",
                $"Le serveur Jellyfin ne trouve aucune machine appelée « {root.Host} ».",
                "Vérifie l'orthographe. Si l'adresse s'ouvre dans ton navigateur, le serveur Jellyfin utilise un autre DNS : essaie l'adresse IP locale, par exemple http://192.168.1.10:5000.",
                technical);
        }

        if (Find<AuthenticationException>(ex) != null || kind == HttpRequestError.SecureConnectionError)
        {
            return FromTls(root, technical);
        }

        switch (socket?.SocketErrorCode)
        {
            case SocketError.ConnectionRefused:
                return new(Server, "Rien ne répond à cette adresse",
                    $"La machine « {root.Host} » existe, mais elle refuse la connexion sur le port {root.Port}.",
                    root.IsLoopback && InContainer
                        ? $"Jellyfin tourne dans un conteneur : sauf en réseau « host », « {root.Host} » désigne ce conteneur, pas ta machine. Mets l'adresse IP de la machine, ou le nom du conteneur d'Ask."
                        : "Vérifie qu'Ask est démarré et que le port est le bon (5000 d'habitude).",
                    technical);
            case SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.HostDown:
                return new(Server, "Cette machine est injoignable",
                    $"Aucun chemin réseau ne mène du serveur Jellyfin à « {root.Host} ».",
                    "Vérifie l'adresse IP, que la machine est allumée et qu'elle est sur le même réseau que Jellyfin.",
                    technical);
            case SocketError.ConnectionReset:
                return Cut(root, technical);
        }

        if (ex is OperationCanceledException || Find<TimeoutException>(ex) != null || socket?.SocketErrorCode == SocketError.TimedOut)
        {
            return new(Server, "Le site met trop longtemps à répondre",
                $"Le serveur Jellyfin a attendu {where} sans obtenir de réponse.",
                "Un pare-feu bloque peut-être ce port, ou la machine est éteinte. Si c'est ton adresse publique, essaie plutôt l'adresse locale d'Ask : beaucoup de box ne savent pas rappeler leur propre adresse publique.",
                technical);
        }

        if (kind == HttpRequestError.ConfigurationLimitExceeded)
        {
            return NotAsk(root, technical);
        }

        if (kind is HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse)
        {
            return Cut(root, technical);
        }

        return new(Server, "La connexion au site a échoué", $"Le serveur Jellyfin n'a pas pu parler à {where}.",
            "Vérifie l'adresse et qu'Ask est démarré. Le détail technique dit ce qui s'est passé.", technical);
    }

    /// <summary>Something answered, and it is not Ask.</summary>
    public static AskProblem FromStatus(Uri root, HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var technical = $"HTTP {status} {response.ReasonPhrase} — {response.RequestMessage?.RequestUri}";
        if (status is >= 300 and < 400)
        {
            var target = response.Headers.Location;
            var host = target is { IsAbsoluteUri: true } ? target.Host : root.Host;
            return new(Ask, "Une page de connexion bloque le passage",
                $"Au lieu d'Ask, cette adresse renvoie vers « {host} ». C'est souvent une protection placée devant le site (Authelia, Cloudflare Access…).",
                "Utilise l'adresse locale d'Ask, qui ne passe pas par cette protection, ou laisse passer « /api/ » dans ses réglages.",
                technical + " → " + target);
        }

        if (status == 401)
        {
            return new(Ask, "Le site est protégé par un mot de passe",
                "Le serveur demande un identifiant avant même d'arriver à Ask.",
                "Utilise l'adresse locale d'Ask, ou retire cette protection pour « /api/ ».", technical);
        }

        if (status is 403 or 429)
        {
            var cloudflare = response.Headers.Contains("cf-ray");
            return new(Ask, "Le site refuse le serveur Jellyfin",
                (cloudflare ? "Cloudflare" : "Le serveur placé devant Ask") + " a bloqué la demande : il l'a sans doute prise pour un robot.",
                "Utilise l'adresse locale d'Ask, ou autorise l'adresse IP du serveur Jellyfin.", technical);
        }

        if (status is 502 or 503 or 504 or (>= 520 and <= 530))
        {
            return new(Ask, "Le site est en ligne, mais pas Ask",
                "Le serveur placé devant Ask répond, mais il n'arrive pas à joindre Ask lui-même.",
                "Vérifie que le conteneur d'Ask est démarré, puis réessaie.", technical);
        }

        return status >= 500
            ? new(Ask, "Ask a rencontré une erreur", "Le site répond, mais par une erreur interne.",
                "Regarde le journal du conteneur d'Ask, puis redémarre-le si besoin.", technical)
            : NotAsk(root, technical);
    }

    /// <summary>Ask answered, and did not open a session.</summary>
    public static AskProblem FromSession(HttpStatusCode status, bool saidByAsk, string technical) => status switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => new(Ask, "Ask doit être mis à jour",
            "C'est bien Ask, mais cette version ne connaît pas encore AskFin.",
            "Redéploie Ask avec sa dernière version, puis réessaie.", technical),
        HttpStatusCode.Unauthorized when saidByAsk => new(Account, "Ask ne reconnaît pas ton compte Jellyfin",
            "Ask a demandé à son Jellyfin qui tu es, et celui-ci ne te connaît pas. Ask est sans doute relié à un autre serveur Jellyfin.",
            "Dans la configuration d'Ask, vérifie que JELLYFIN_URL mène à ce Jellyfin-ci.", technical),
        HttpStatusCode.Forbidden when saidByAsk => new(Account, "Ton compte est désactivé dans Ask",
            "Ask te reconnaît, mais ton compte y a été désactivé.",
            "Réactive-le dans Ask, à la page des utilisateurs.", technical),
        HttpStatusCode.BadGateway when saidByAsk => new(Account, "Ask n'arrive pas à joindre Jellyfin",
            "Ask fonctionne, mais il n'a pas pu demander à Jellyfin qui tu es.",
            "Dans la configuration d'Ask, vérifie JELLYFIN_URL : l'adresse doit marcher depuis le conteneur d'Ask.", technical),
        _ => new(Account, "Ask n'a pas pu ouvrir ta session",
            "Ask répond, mais il a échoué en ouvrant ta session.",
            "Regarde le journal du conteneur d'Ask, puis réessaie.", technical)
    };

    public static AskProblem NotAsk(Uri root, string technical) => new(Ask, "Ce site n'est pas Ask",
        $"Un site répond bien à {root.GetLeftPart(UriPartial.Authority)}, mais ce n'est pas Ask.",
        "Vérifie l'adresse et le port. Ouvre-la dans ton navigateur : tu dois voir la page de connexion d'Ask.", technical);

    public static AskProblem IsJellyfin(Uri root) => new(Ask, "C'est l'adresse de Jellyfin",
        $"À {root.GetLeftPart(UriPartial.Authority)}, c'est Jellyfin qui répond, pas Ask.",
        "Mets l'adresse du site où tu traites les demandes.");

    private static AskProblem FromTls(Uri root, string technical)
    {
        if (technical.Contains("frame", StringComparison.OrdinalIgnoreCase) || technical.Contains("wrong version", StringComparison.OrdinalIgnoreCase))
        {
            return new(Server, "Cette adresse n'est pas en https",
                $"Le port {root.Port} de « {root.Host} » répond, mais sans chiffrement.",
                $"Essaie avec http:// : http://{root.Authority}", technical);
        }

        var why = technical.Contains("NameMismatch", StringComparison.Ordinal) ? $"Le certificat présenté n'est pas au nom de « {root.Host} »."
            : technical.Contains("NotTimeValid", StringComparison.Ordinal) ? "Le certificat du site est périmé, ou l'horloge du serveur Jellyfin est fausse."
            : technical.Contains("UntrustedRoot", StringComparison.Ordinal) || technical.Contains("PartialChain", StringComparison.Ordinal)
                ? "Le certificat du site n'est pas signé par une autorité reconnue (certificat fait maison ?)."
                : "La connexion sécurisée n'a pas pu s'établir.";
        return new(Server, "Le certificat https du site est refusé", why,
            "Renouvelle ou corrige le certificat, ou utilise l'adresse locale d'Ask en http://.", technical);
    }

    private static AskProblem Cut(Uri root, string technical) => new(Server, "Le site a coupé la connexion",
        $"« {root.Host} » a accepté la connexion sur le port {root.Port}, puis l'a fermée sans réponse valable.",
        root.Scheme == Uri.UriSchemeHttp
            ? "Ce port attend peut-être du https : essaie avec https://. Sinon, vérifie que c'est bien le port d'Ask."
            : "Vérifie que c'est bien le port d'Ask.",
        technical);

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is T found)
            {
                return found;
            }
        }

        return null;
    }

    private static string Flatten(Exception? ex)
    {
        var parts = new List<string>();
        for (; ex != null; ex = ex.InnerException)
        {
            if (!parts.Contains(ex.Message))
            {
                parts.Add(ex.Message);
            }
        }

        return string.Join(" → ", parts);
    }
}
