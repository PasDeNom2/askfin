using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>Who is asking. The token is their own: Ask decides what they may do.</summary>
public record AppPerson(Guid Id, string Token, bool IsAdmin);

/// <summary>
/// Builds the tab as blocks (docs/APPS.md) for the applications that draw their own interface. The web tab
/// (Web/client.js) does not use it.
/// </summary>
public partial class AppPages
{
    /// <summary>Raised only when an older application could no longer draw the tab at all.</summary>
    public const int Schema = 1;

    private const int MaxCached = 200;

    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private static readonly Dictionary<string, string> Statuses = new()
    {
        ["pending"] = "En attente", ["approved"] = "Acceptée", ["downloading"] = "Téléchargement", ["available"] = "Disponible",
        ["rejected"] = "Refusée", ["failed"] = "Échec", ["cancelled"] = "Annulée"
    };

    private static readonly Dictionary<string, string> Tones = new()
    {
        ["pending"] = "warning", ["approved"] = "info", ["downloading"] = "info", ["available"] = "success",
        ["rejected"] = "danger", ["failed"] = "danger", ["cancelled"] = "neutral"
    };

    private static readonly (string Kind, string Title)[] Rows =
        [("movie", "Films du moment"), ("tv", "Séries du moment"), ("anime", "Animes populaires")];

    private static readonly string[] Running = ["pending", "approved", "downloading"];

    private static readonly string[] Steps = ["Demandée", "Acceptée", "Téléchargement", "Disponible"];

    private static readonly Dictionary<string, (string Text, string Icon)> Events = new()
    {
        ["request_created"] = ("Une demande à valider", "playlist_add"),
        ["request_approved"] = ("Ta demande est acceptée", "check_circle"),
        ["request_rejected"] = ("Ta demande est refusée", "block"),
        ["download_started"] = ("Le téléchargement a commencé", "download"),
        ["request_available"] = ("Prêt à regarder", "play_circle"),
        ["request_failed"] = ("Le téléchargement a échoué", "error"),
        ["subscription_new"] = ("Du nouveau dans tes suivis", "notifications"),
        ["subscription_done"] = ("Suivi terminé", "notifications")
    };

    private readonly AskClient _ask;
    private readonly LibraryLookup _library;
    private readonly ConcurrentDictionary<string, (DateTime Until, JsonObject Title)> _titles = new();

    public AppPages(AskClient ask, LibraryLookup library)
    {
        _ask = ask;
        _library = library;
    }

    // ---- What the application calls ----------------------------------------

    /// <summary>What an application needs to show the tab, or to know that it must not.</summary>
    public static JsonObject Describe()
    {
        var cfg = Plugin.Instance!.Configuration;
        return new JsonObject
        {
            ["schema"] = Schema,
            ["enabled"] = cfg.TabEnabled && AskAddress.ParseBase(cfg.AskUrl) != null,
            ["name"] = string.IsNullOrWhiteSpace(cfg.TabName) ? "Demande" : cfg.TabName.Trim(),
            ["icon"] = "playlist_add",
            ["pages"] = new JsonArray(
                new JsonObject { ["title"] = "Découvrir", ["page"] = "discover" },
                new JsonObject { ["title"] = "Mes demandes", ["page"] = "requests", ["news"] = true }),
            ["search"] = "search?q={q}",
            ["newsSeconds"] = 30
        };
    }

    public async Task<JsonObject> PageAsync(AppPerson who, string page, Func<string, string> query, CancellationToken ct)
    {
        try
        {
            if (page == "discover")
            {
                return await DiscoverAsync(who, ct).ConfigureAwait(false);
            }

            if (page == "search")
            {
                return await SearchAsync(who, query("q").Trim(), ct).ConfigureAwait(false);
            }

            if (page == "requests")
            {
                return await RequestsAsync(who, ct).ConfigureAwait(false);
            }

            if (TrendingPath().Match(page) is { Success: true } trending)
            {
                var number = int.TryParse(query("page"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 500) : 1;
                return await TrendingAsync(who, trending.Groups[1].Value, number, ct).ConfigureAwait(false);
            }

            if (TitlePath().Match(page) is { Success: true } title)
            {
                return await TitleAsync(who, title.Groups[1].Value, title.Groups[2].Value, ct).ConfigureAwait(false);
            }

            return Page(string.Empty, Empty("Cette page n'existe plus."));
        }
        catch (AskFailure e)
        {
            return Page(string.Empty, e.ToBlock());
        }
    }

    /// <summary>The choices of a field that depend on what is chosen above it.</summary>
    public async Task<JsonObject> OptionsAsync(AppPerson who, string source, JsonObject values, CancellationToken ct)
    {
        var none = new JsonObject { ["value"] = string.Empty, ["options"] = new JsonArray(Option(string.Empty, "Automatique")) };
        if (QualityPath().Match(source) is not { Success: true } match)
        {
            return none;
        }

        try
        {
            var (type, id) = (match.Groups[1].Value, match.Groups[2].Value);
            var title = await DetailsAsync(who, type, id, ct).ConfigureAwait(false);
            var seasons = await SeasonsAsync(who, title, type, id, values, ct).ConfigureAwait(false);
            if (seasons is JsonArray { Count: 0 })
            {
                return none;
            }

            var imdb = Str(title["imdbID"]);
            var found = await AskAsync(who, "POST", "qualities/" + (Imdb().IsMatch(imdb) ? imdb : string.Empty), string.Empty, new JsonObject
            {
                ["title"] = Str(title["title"]), ["media_type"] = type, ["tmdb_id"] = TmdbId(title, id), ["year"] = Copy(title["year"]),
                ["seasons"] = seasons, ["episodes"] = new JsonArray(), ["pairs"] = new JsonArray()
            }, ct).ConfigureAwait(false);
            return Qualities(found, type);
        }
        catch (AskFailure)
        {
            // Not knowing the sources never prevents from asking.
            return none;
        }
    }

    public async Task<JsonObject> DoAsync(AppPerson who, string action, JsonObject values, CancellationToken ct)
    {
        try
        {
            if (action == "seen")
            {
                await MarkSeenAsync(who, ct).ConfigureAwait(false);
                return Done(string.Empty, "none");
            }

            if (RequestPath().Match(action) is { Success: true } request)
            {
                return await RequestAsync(who, request.Groups[1].Value, request.Groups[2].Value, values, ct).ConfigureAwait(false);
            }

            if (FollowPath().Match(action) is { Success: true } follow)
            {
                var (type, id) = (follow.Groups[1].Value, follow.Groups[2].Value);
                var title = await DetailsAsync(who, type, id, ct).ConfigureAwait(false);
                await AskAsync(who, "POST", "api/subscriptions", string.Empty, Common(title, type, id), ct).ConfigureAwait(false);
                return Done("« " + Str(title["title"]) + " » est suivi : la suite arrivera toute seule.", "reload");
            }

            if (ActPath().Match(action) is { Success: true } act)
            {
                var body = act.Groups[3].Success ? new JsonObject { ["saison"] = int.Parse(act.Groups[3].Value, CultureInfo.InvariantCulture) } : [];
                var said = await AskAsync(who, "POST", $"api/requests/{act.Groups[1].Value}/{act.Groups[2].Value}", string.Empty, body, ct).ConfigureAwait(false);
                return Done(Or(Str(said["message"]), "C'est fait."), "reload");
            }

            if (UnfollowPath().Match(action) is { Success: true } unfollow)
            {
                var said = await AskAsync(who, "DELETE", "api/subscriptions/" + unfollow.Groups[1].Value, string.Empty, [], ct).ConfigureAwait(false);
                return Done(Or(Str(said["message"]), "C'est fait."), "reload");
            }

            return Refused("Cette action n'existe plus.");
        }
        catch (AskFailure e)
        {
            return Refused(string.Join(". ", new[] { e.Message, e.Why }.Where(t => t.Length > 0)));
        }
    }

    /// <summary>What happened since the person last looked. An application compares "when" to the last one it announced.</summary>
    public async Task<JsonObject> NewsAsync(AppPerson who, CancellationToken ct)
    {
        try
        {
            var unread = Unread(await AskAsync(who, "GET", "api/cloche", string.Empty, null, ct).ConfigureAwait(false));
            var known = unread.Where(n => Events.ContainsKey(Str(n["evenement"]))).ToList();
            var items = new JsonArray();
            foreach (var n in known.Take(20))
            {
                var kind = Str(n["evenement"]);
                items.Add(Trim(new JsonObject
                {
                    ["when"] = Str(n["quand"]),
                    ["title"] = Events[kind].Text,
                    ["icon"] = Events[kind].Icon,
                    ["subtitle"] = Str(n["titre"]),
                    ["text"] = kind == "request_approved" ? string.Empty : Str(n["detail"]),
                    ["image"] = Image(n["affiche"]),
                    ["tone"] = kind switch
                    {
                        "request_rejected" or "request_failed" => "danger",
                        "request_available" => "success",
                        "request_created" => "warning",
                        _ => "info"
                    },
                    // Approving is done in Ask, not here.
                    ["action"] = kind == "request_created" ? null : Open("requests")
                }));
            }

            return new JsonObject { ["count"] = known.Count, ["items"] = items };
        }
        catch (AskFailure)
        {
            // The tab itself says what is wrong, to whoever opens it.
            return new JsonObject { ["count"] = 0, ["items"] = new JsonArray(), ["unavailable"] = true };
        }
    }

    // ---- Discover ----------------------------------------------------------

    private async Task<JsonObject> DiscoverAsync(AppPerson who, CancellationToken ct)
    {
        var rows = await Task.WhenAll(Rows.Select(async row =>
        {
            try
            {
                return (Found: await AskAsync(who, "GET", "trending/" + row.Kind, "?page=1", null, ct).ConfigureAwait(false), Failure: (AskFailure?)null);
            }
            catch (AskFailure e)
            {
                return (Found: new JsonObject(), Failure: e);
            }
        })).ConfigureAwait(false);

        // One explanation, not one per row.
        if (rows.Select(r => r.Failure).FirstOrDefault(f => f is { Broken: true }) is { } broken)
        {
            return Page(string.Empty, broken.ToBlock());
        }

        var lists = rows.Select(r => Askable(r.Found["results"])).ToList();
        var here = Locate(who, lists.SelectMany(l => l));
        var blocks = new List<JsonObject?> { new() { ["type"] = "search", ["placeholder"] = "Un film, une série, un anime…", ["page"] = "search?q={q}" } };
        if (lists[0].FirstOrDefault(m => Image(m["backdrop"]) != null && Str(m["overview"]).Length > 0 && Badge(m, here) == null) is { } first)
        {
            blocks.Add(Trim(new JsonObject
            {
                ["type"] = "hero",
                ["title"] = Str(first["title"]),
                ["subtitle"] = Join("Film du moment", Year(first["year"]), Rating(first["rating"])),
                ["text"] = Str(first["overview"]),
                ["image"] = Image(first["backdrop"]),
                ["buttons"] = new JsonArray(Button("Demander", "add", Open(TitlePage(first)), true))
            }));
        }

        for (var i = 0; i < Rows.Length; i++)
        {
            if (rows[i].Failure is { } failure)
            {
                blocks.Add(new JsonObject { ["type"] = "text", ["title"] = Rows[i].Title, ["text"] = failure.Message });
            }
            else if (lists[i].Count > 0)
            {
                blocks.Add(Trim(new JsonObject
                {
                    ["type"] = "row",
                    ["title"] = Rows[i].Title,
                    ["items"] = Cards(lists[i], here),
                    ["more"] = Whole(rows[i].Found["total_pages"]) > 1 ? $"trending/{Rows[i].Kind}?page=2" : null
                }));
            }
        }

        return Page(string.Empty, [.. blocks]);
    }

    private async Task<JsonObject> TrendingAsync(AppPerson who, string kind, int page, CancellationToken ct)
    {
        var found = await AskAsync(who, "GET", "trending/" + kind, "?page=" + page.ToString(CultureInfo.InvariantCulture), null, ct).ConfigureAwait(false);
        var list = Askable(found["results"]);
        return Page(Rows.First(r => r.Kind == kind).Title, Trim(new JsonObject
        {
            ["type"] = "grid",
            ["items"] = Cards(list, Locate(who, list)),
            ["more"] = page < Whole(found["total_pages"]) && page < 500 ? $"trending/{kind}?page={page + 1}" : null
        }));
    }

    private async Task<JsonObject> SearchAsync(AppPerson who, string text, CancellationToken ct)
    {
        if (text.Length == 0)
        {
            return Page(string.Empty, Empty("Tape le nom d'un film, d'une série ou d'un anime."));
        }

        text = text.Length > 200 ? text[..200] : text;
        var list = Askable((await AskAsync(who, "GET", "search", "?q=" + Uri.EscapeDataString(text), null, ct).ConfigureAwait(false))["results"]);
        return Page(text, list.Count == 0
            ? Empty("Aucun résultat pour « " + text + " ».")
            : new JsonObject { ["type"] = "grid", ["items"] = Cards(list, Locate(who, list)) });
    }

    private JsonArray Cards(IEnumerable<JsonObject> list, Here here) =>
        new([.. list.Select(m => (JsonNode)Trim(new JsonObject
        {
            ["title"] = Str(m["title"]),
            ["subtitle"] = Join(Year(m["year"]), Str(m["media_type"]) == "tv" ? "Série" : "Film"),
            ["image"] = Image(m["poster"]),
            ["badge"] = Badge(m, here),
            ["action"] = Open(TitlePage(m))
        }))]);

    private static JsonObject? Badge(JsonObject m, Here here)
    {
        var status = Str(m["request_status"]);
        return Yes(m["in_library"]) || here.Find(m) != null || status == "available" ? Badge("available")
            : status.Length > 0 ? Badge(status) : null;
    }

    private static JsonObject Badge(string status) => new()
    {
        ["text"] = Statuses.GetValueOrDefault(status, status), ["tone"] = Tones.GetValueOrDefault(status, "neutral")
    };

    // ---- One title ---------------------------------------------------------

    private async Task<JsonObject> TitleAsync(AppPerson who, string type, string id, CancellationToken ct)
    {
        var title = await DetailsAsync(who, type, id, ct).ConfigureAwait(false);
        var statusQuery = Query(("ids", id), ("media_type", type), ("title", Str(title["title"])), ("year", Str(title["year"])));
        var statusCall = AskAsync(who, "GET", "api/media-status", statusQuery, null, ct);
        var meCall = Optional(AskAsync(who, "GET", "api/me", string.Empty, null, ct));
        var state = (await statusCall.ConfigureAwait(false))[id] as JsonObject ?? [];
        var me = await meCall.ConfigureAwait(false);

        var series = type == "tv";
        var item = Locate(who, [new JsonObject { ["media_type"] = type, ["tmdb_id"] = id }]).Find(type, id);
        var status = Str(state["request_status"]);
        var running = Running.Contains(status);
        var owned = Yes(state["in_library"]) || status == "available";
        var blocked = running || (!series && owned);
        // Watchable without being on the disk: a friend's server. It can still be asked for.
        var elsewhere = !owned && item != null;

        var blocks = new List<JsonObject?>
        {
            Trim(new JsonObject
            {
                ["type"] = "header",
                ["title"] = Str(title["title"]),
                ["subtitle"] = Join(Year(title["year"]), series ? "Série" : "Film", Whole(title["runtime"]) > 0 ? Whole(title["runtime"]) + " min" : string.Empty,
                    Rating(title["rating"]), string.Join(", ", Objects<JsonNode>(title["genres"]).Select(Str).Where(g => g.Length > 0).Take(3))),
                ["text"] = Or(Str(title["overview"]), "Pas de résumé en français."),
                ["image"] = Image(title["poster"]),
                ["backdrop"] = Image(title["backdrop"])
            })
        };

        if (elsewhere)
        {
            var friends = Objects<JsonNode>(state["chez_un_ami"]).Select(Str).Where(n => n.Length > 0 && n != "un ami").ToList();
            blocks.Add(Notice("success", "check_circle", "Disponible dans Jellyfin" + (friends.Count > 0 ? ", chez " + string.Join(" et ", friends) : string.Empty) + "."));
        }

        if (running)
        {
            blocks.Add(Notice("info", "schedule", "Déjà demandé : " + Statuses[status].ToLowerInvariant() + "."));
        }
        else if (owned)
        {
            blocks.Add(Notice("success", "check_circle", series ? "Dans Jellyfin." : "Ce film est déjà dans Jellyfin."));
        }

        var buttons = new JsonArray();
        if (item != null)
        {
            buttons.Add(Button("Regarder", "play_arrow", Watch(item), blocked || (elsewhere && !series)));
        }

        if (Yes((title["airing"] as JsonObject)?["ongoing"]))
        {
            var followed = Yes(state["subscribed"]);
            var follow = Button(followed ? "Déjà suivi" : series ? "Suivre la série" : "Suivre la sortie", "notifications", Do($"follow/{type}/{id}"), false);
            follow["disabled"] = followed;
            buttons.Add(follow);
        }

        if (buttons.Count > 0)
        {
            blocks.Add(new JsonObject { ["type"] = "buttons", ["buttons"] = buttons });
        }

        if (!blocked)
        {
            var form = await FormAsync(who, title, type, id, item, ct).ConfigureAwait(false);
            form["collapsed"] = elsewhere && !series ? "Demander quand même" : null;
            if (me["quota"] is JsonObject quota && !Yes(quota["unlimited"]))
            {
                form["help"] = $"Il te reste {Str(quota["remaining_gb"]).Replace('.', ',')} Go sur {Str(quota["quota_gb"]).Replace('.', ',')} ce mois-ci.";
            }

            blocks.Add(Trim(form));
        }

        return Page(Str(title["title"]), [.. blocks]);
    }

    private async Task<JsonObject> FormAsync(AppPerson who, JsonObject title, string type, string id, string? item, CancellationToken ct)
    {
        var fields = new JsonArray();
        var help = string.Empty;
        if (type == "tv")
        {
            var scope = await ScopeAsync(who, title, id, item != null, ct).ConfigureAwait(false);
            var missing = scope.Missing;
            fields.Add(new JsonObject
            {
                ["type"] = "choice", ["id"] = "scope", ["label"] = "Que demander ?", ["value"] = "all",
                ["options"] = new JsonArray(
                    Option("all", "Tout ce qui manque", missing == null ? null : missing > 0 ? Count(missing.Value, "épisode") : "rien pour l'instant"),
                    Option("pick", "Choisir les saisons"))
            });
            fields.Add(new JsonObject
            {
                ["type"] = "multi", ["id"] = "seasons", ["label"] = "Saisons", ["value"] = new JsonArray(),
                ["when"] = new JsonObject { ["field"] = "scope", ["is"] = "pick" },
                ["options"] = new JsonArray([.. scope.Seasons.Select(s =>
                {
                    var option = Option(s.Number.ToString(CultureInfo.InvariantCulture), "Saison " + s.Number, s.Detail);
                    option["disabled"] = s.Complete;
                    return (JsonNode)option;
                })])
            });
            help = scope.Next.Length > 0 ? "Prochain épisode : " + scope.Next : string.Empty;
        }

        fields.Add(new JsonObject
        {
            ["type"] = "choice", ["id"] = "quality", ["label"] = "Qualité", ["value"] = string.Empty, ["display"] = "menu",
            ["options"] = new JsonArray(Option(string.Empty, "Automatique")),
            ["source"] = $"quality/{type}/{id}",
            ["loading"] = "Recherche des sources…",
            ["dependsOn"] = type == "tv" ? new JsonArray("scope", "seasons") : new JsonArray()
        });
        fields.Add(new JsonObject
        {
            ["type"] = "text", ["id"] = "note", ["label"] = "Un mot pour l'administrateur (facultatif)", ["value"] = string.Empty, ["max"] = 500, ["lines"] = 2
        });
        return new JsonObject
        {
            ["type"] = "form", ["title"] = "Demander", ["text"] = help, ["fields"] = fields,
            ["submit"] = Button("Envoyer la demande", "check", Do($"request/{type}/{id}"), true)
        };
    }

    private sealed record Season(int Number, int Out, int Left, bool Complete, bool Watchable, string Detail);

    /// <param name="Missing">Episodes left to ask for, or null when Ask does not know.</param>
    /// <param name="Partial">Some seasons are complete at a friend's: "everything" must then name the others.</param>
    private sealed record Scope(IReadOnlyList<Season> Seasons, int? Missing, bool Partial, string Next)
    {
        public IEnumerable<Season> Remaining => Seasons.Where(s => !s.Complete && !s.Watchable && s.Out > 0);
    }

    private async Task<Scope> ScopeAsync(AppPerson who, JsonObject title, string id, bool inJellyfin, CancellationToken ct)
    {
        var cover = await Optional(AskAsync(who, "GET", "api/couverture",
            Query(("tmdb_id", id), ("title", Str(title["title"])), ("year", Str(title["year"])), ("imdb_id", Str(title["imdbID"]))), null, ct)).ConfigureAwait(false);
        var watchable = inJellyfin ? _library.Seasons(who.Id, id) : [];
        var known = Yes(cover["connue"]);
        var seasons = new List<Season>();
        foreach (var s in Objects<JsonObject>(known ? cover["saisons"] : title["seasons_info"]))
        {
            var number = (int)Whole(s["season"]);
            var released = (int)Whole(known ? s["sortis"] : s["episodes"]);
            var left = known ? Math.Max(0, released - (int)Whole(s["presents"])) : released;
            var complete = known && left == 0;
            var there = !complete && released > 0 && watchable.GetValueOrDefault(number) >= released;
            var detail = there ? "disponible"
                : !known ? Count(released, "épisode")
                : released == 0 ? "pas encore sortie"
                : left == 0 ? "déjà là"
                : left < released ? $"{left} {(left > 1 ? "épisodes manquants" : "épisode manquant")}"
                : Count(released, "épisode");
            seasons.Add(new Season(number, released, left, complete, there, detail));
        }

        var partial = seasons.Any(s => s.Watchable);
        var scope = new Scope(seasons, null, partial, Str(cover["prochain_libelle"]));
        return scope with { Missing = partial ? scope.Remaining.Sum(s => s.Left) : known ? Objects<JsonNode>(cover["manquants"]).Count() : null };
    }

    /// <summary>The seasons as Ask wants them: null for a film, "all", or a list (empty when nothing is chosen).</summary>
    private async Task<JsonNode?> SeasonsAsync(AppPerson who, JsonObject title, string type, string id, JsonObject values, CancellationToken ct)
    {
        if (type != "tv")
        {
            return null;
        }

        if (Str(values["scope"]) == "pick")
        {
            return new JsonArray([.. Objects<JsonNode>(values["seasons"]).Select(Str)
                .Where(s => s.Length is > 0 and < 5 && s.All(char.IsAsciiDigit)).Distinct().Take(200)
                .Select(s => (JsonNode)JsonValue.Create(int.Parse(s, CultureInfo.InvariantCulture)))]);
        }

        var item = Locate(who, [new JsonObject { ["media_type"] = type, ["tmdb_id"] = id }]).Find(type, id);
        if (item == null)
        {
            return "all";
        }

        // Ask only counts the disk: what a friend already has in full is not asked for again.
        var scope = await ScopeAsync(who, title, id, true, ct).ConfigureAwait(false);
        return scope.Partial ? new JsonArray([.. scope.Remaining.Select(s => (JsonNode)JsonValue.Create(s.Number))]) : "all";
    }

    private static JsonObject Qualities(JsonObject found, string type)
    {
        var offers = Objects<JsonObject>(found["offres"]).GroupBy(o => Str(o["quality"])).ToDictionary(g => g.Key, g => g.Last());
        var recommended = Str(found["recommended"]);
        var names = Objects<JsonNode>(found["qualities"]).Select(Str).Where(q => q.Length > 0).Distinct().ToList();
        var episodes = Whole(found["episodes"]);

        string Weight(string quality) => offers.TryGetValue(quality, out var o) ? Size(o["total"]) : string.Empty;
        string? Explain(string quality)
        {
            if (Yes(found["en_salle"]))
            {
                return "Pas encore sorti en ligne : la demande attendra la vraie version.";
            }

            if (names.Count == 0)
            {
                return "Aucune source pour l'instant : la demande partira dès qu'un fichier apparaîtra.";
            }

            return Weight(quality) is { Length: > 0 } weight
                ? $"Taille totale : environ {weight}" + (type == "tv" && episodes > 1 && Size(offers[quality]["unitaire"]) is { Length: > 0 } each
                    ? $" ({episodes} épisodes de {each})" : string.Empty) + "."
                : null;
        }

        var options = new JsonArray(Option(string.Empty, "Automatique (conseillé)", Weight(recommended) is { Length: > 0 } w ? "environ " + w : null, Explain(recommended)));
        foreach (var q in names)
        {
            options.Add(Option(q, q + (q == recommended ? " (conseillée)" : string.Empty), Weight(q), Explain(q)));
        }

        return new JsonObject { ["value"] = string.Empty, ["options"] = options };
    }

    private async Task<JsonObject> RequestAsync(AppPerson who, string type, string id, JsonObject values, CancellationToken ct)
    {
        var title = await DetailsAsync(who, type, id, ct).ConfigureAwait(false);
        var seasons = await SeasonsAsync(who, title, type, id, values, ct).ConfigureAwait(false);
        if (seasons is JsonArray { Count: 0 })
        {
            return Refused(Str(values["scope"]) == "pick" ? "Choisis au moins une saison." : "Tout ce qui est sorti est déjà disponible dans Jellyfin.");
        }

        var note = Str(values["note"]).Trim();
        var body = Common(title, type, id);
        body["seasons"] = seasons;
        body["episodes"] = new JsonArray();
        body["quality"] = Str(values["quality"]);
        body["note"] = note.Length > 500 ? note[..500] : note;
        var said = await AskAsync(who, "POST", "api/requests", string.Empty, body, ct).ConfigureAwait(false);
        return Done(Or(Str(said["message"]), "Demande envoyée."), "close");
    }

    private static JsonObject Common(JsonObject title, string type, string id) => new()
    {
        ["media_type"] = type, ["tmdb_id"] = TmdbId(title, id), ["imdb_id"] = Str(title["imdbID"]), ["title"] = Copy(title["title"]),
        ["year"] = Copy(title["year"]), ["poster_url"] = Copy(title["poster"]), ["overview"] = Copy(title["overview"])
    };

    // ---- My requests -------------------------------------------------------

    private async Task<JsonObject> RequestsAsync(AppPerson who, CancellationToken ct)
    {
        var requestsCall = AskAsync(who, "GET", "api/requests", "?scope=mine&limit=100", null, ct);
        var followedCall = Optional(AskAsync(who, "GET", "api/subscriptions", string.Empty, null, ct));
        var requests = Objects<JsonObject>((await requestsCall.ConfigureAwait(false))["requests"]).ToList();
        var followed = Objects<JsonObject>((await followedCall.ConfigureAwait(false))["items"]).ToList();
        var here = Locate(who, requests);

        var active = requests.Where(r => Str(r["status"]) is "approved" or "downloading" || Yes(r["attend_debrid"])).Take(10).ToList();
        var progress = new Dictionary<JsonObject, JsonObject>();
        foreach (var (r, p) in await Task.WhenAll(active.Select(async r =>
            (r, await Optional(AskAsync(who, "GET", $"api/requests/{Whole(r["id"])}/progress", string.Empty, null, ct)).ConfigureAwait(false)))).ConfigureAwait(false))
        {
            progress[r] = p;
        }

        var blocks = new List<JsonObject?>();
        if (requests.Count > 0)
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "list",
                ["items"] = new JsonArray([.. requests.Select(r => (JsonNode)RequestLine(r, progress.GetValueOrDefault(r) ?? [], here.Find(r)))])
            });
        }

        if (followed.Count > 0)
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "list",
                ["title"] = "Mes suivis",
                ["items"] = new JsonArray([.. followed.Select(x => (JsonNode)Trim(new JsonObject
                {
                    ["id"] = "s" + Whole(x["id"]),
                    ["title"] = Str(x["title"]),
                    ["subtitle"] = Year(x["year"]),
                    ["text"] = Str(x["got_label"]) is { Length: > 0 } got ? "Reçu jusqu'à " + got : "La suite arrivera dès sa sortie",
                    ["image"] = Image(x["poster_url"]),
                    ["buttons"] = new JsonArray(Button("Ne plus suivre", null, Do($"unfollow/{Whole(x["id"])}", "Ne plus suivre « " + Str(x["title"]) + " » ?"), false))
                }))])
            });
        }

        if (blocks.Count == 0)
        {
            blocks.Add(Empty("Choisis un titre dans Découvrir : tu suivras son avancement ici.", "Tu n'as encore rien demandé"));
        }

        var page = Page("Mes demandes", [.. blocks]);
        page["onShow"] = Do("seen");
        if (requests.Any(r => Running.Contains(Str(r["status"]))))
        {
            page["refreshSeconds"] = active.Count > 0 ? 5 : 20;
        }

        return page;
    }

    private static JsonObject RequestLine(JsonObject r, JsonObject p, string? item)
    {
        var id = Whole(r["id"]);
        var status = Str(r["status"]);
        var buttons = new JsonArray();
        if (item != null)
        {
            buttons.Add(Button("Regarder", "play_arrow", Watch(item), true));
        }

        if (Yes(r["is_mine"]) && status == "pending")
        {
            buttons.Add(Button("Annuler", null, Do($"requests/{id}/cancel", "Annuler la demande de « " + Str(r["title"]) + " » ?"), false));
        }

        if (Yes(r["can_retry"]))
        {
            buttons.Add(Button("Relancer", "refresh", Do($"requests/{id}/retry"), false));
        }

        foreach (var season in Objects<JsonNode>(r["vostfr_proposees"]).Select(Whole).Where(n => n is >= 0 and < 10000))
        {
            buttons.Add(Button($"Saison {season} en VOSTFR", null, Do($"requests/{id}/vostfr/{season}"), false));
        }

        return Trim(new JsonObject
        {
            ["id"] = "r" + id,
            ["title"] = Str(r["title"]),
            ["subtitle"] = Join(Year(r["year"]), Asked(r), Str(r["quality"]), Or(Size(r["actual_bytes"]), Size(r["estimated_bytes"]))),
            ["text"] = Detail(r, p, status),
            ["image"] = Image(r["poster_url"]),
            ["badge"] = Badge(status),
            ["dimmed"] = status is "cancelled" or "rejected" ? true : null,
            ["steps"] = StepsOf(status, p),
            ["progress"] = Transfer(r, p, status),
            ["buttons"] = buttons.Count > 0 ? buttons : null
        });
    }

    private static string Asked(JsonObject r)
    {
        if (Str(r["media_type"]) != "tv")
        {
            return "Film";
        }

        if (Objects<JsonNode>(r["episodes"]).Count() is > 0 and var n)
        {
            return Count(n, "épisode");
        }

        return r["seasons"] is JsonArray seasons ? (seasons.Count > 1 ? "Saisons " : "Saison ") + string.Join(", ", seasons.Select(Str)) : "Série complète";
    }

    private static string Detail(JsonObject r, JsonObject p, string status)
    {
        if (status == "pending")
        {
            return "En attente : un administrateur doit l'accepter.";
        }

        if (Running.Contains(status) || Yes(r["attend_debrid"]))
        {
            // "Téléchargement" alone: the current step already says so.
            return p["avancement"] is JsonObject a
                ? Join(Str(a["texte"]) == "Téléchargement" ? string.Empty : Str(a["texte"]), Str(a["note"]))
                : status == "approved" ? "Acceptée, le téléchargement démarre" : "En cours";
        }

        return status switch
        {
            "failed" => (Str(r["error_message"]) + " " + Str(r["guet"])).Trim(),
            "rejected" => Str(r["decision_note"]),
            _ => string.Empty
        };
    }

    private static JsonObject? StepsOf(string status, JsonObject p)
    {
        var current = Array.IndexOf(Running, status);
        if (current < 0)
        {
            return null;
        }

        if (current == 1 && p["avancement"] is JsonObject a && Str(a["cle"]) != "recherche")
        {
            current = 2;
        }

        return new JsonObject { ["labels"] = new JsonArray([.. Steps.Select(s => (JsonNode)s)]), ["current"] = current };
    }

    /// <summary>The bar and what it means: share, volume, speed, time left.</summary>
    private static JsonObject? Transfer(JsonObject r, JsonObject p, string status)
    {
        if (status is not ("approved" or "downloading") && !Yes(r["attend_debrid"]))
        {
            return null;
        }

        var a = p["avancement"] as JsonObject ?? [];
        double percent;
        string text;
        if (Str(a["cle"]) == "debrid" && a["debrid"] is JsonObject d && Number(d["pourcent"]) > 0)
        {
            percent = Number(d["pourcent"]);
            text = Join(Str(d["taille_fmt"]) is { Length: > 0 } size ? Or(Str(d["fait_fmt"]), "0 Mo") + " sur " + size : string.Empty, Speed(d["debit_mbps"]), Left(d["eta_s"]));
        }
        else if (status == "downloading" && Number(p["total"]) > 0)
        {
            percent = Number(p["progress"]);
            text = Join(Size(p["downloaded_bytes"]) is { Length: > 0 } got && Size(p["total_bytes"]) is { Length: > 0 } total ? got + " sur " + total : string.Empty,
                Speed(p["speed_mbps"]), Str(a["cle"]) == "transfert" ? Left(p["eta_s"]) : string.Empty);
        }
        else
        {
            return null;
        }

        return new JsonObject { ["percent"] = (int)Math.Clamp(Math.Floor(percent), 0, 100), ["text"] = text };
    }

    // ---- News --------------------------------------------------------------

    private async Task MarkSeenAsync(AppPerson who, CancellationToken ct)
    {
        var unread = Unread(await AskAsync(who, "GET", "api/cloche", string.Empty, null, ct).ConfigureAwait(false));
        // What the tab does not show must stay unread in Ask.
        if (unread.Count > 0 && unread.All(n => Events.ContainsKey(Str(n["evenement"]))))
        {
            await AskAsync(who, "POST", "api/cloche/vues", string.Empty, [], ct).ConfigureAwait(false);
        }
    }

    private static List<JsonObject> Unread(JsonObject bell) => Objects<JsonObject>(bell["items"]).Where(n => !Yes(n["vu"])).ToList();

    // ---- Ask and Jellyfin --------------------------------------------------

    private sealed class AskFailure(string message, bool broken, string why = "", string fix = "") : Exception(message)
    {
        public bool Broken { get; } = broken;

        public string Why { get; } = why;

        public JsonObject ToBlock() => Trim(new JsonObject
        {
            ["type"] = "error", ["title"] = Broken && Why.Length == 0 ? "Les demandes sont indisponibles" : Message,
            ["text"] = Why.Length > 0 ? Why + (fix.Length > 0 ? "\n\nÀ faire : " + fix : string.Empty) : Broken ? Message : string.Empty, ["retry"] = true
        });
    }

    private async Task<JsonObject> AskAsync(AppPerson who, string method, string path, string query, JsonObject? body, CancellationToken ct)
    {
        if (who.Id == Guid.Empty || who.Token.Length == 0)
        {
            throw new AskFailure("Il faut être connecté avec un compte Jellyfin.", false);
        }

        // The same fence as the web tab.
        if (!AskRoutes.IsAllowed(method, path))
        {
            throw new AskFailure("Action inconnue.", false);
        }

        var reply = await _ask.SendAsync(who.Id, who.Token, method, path, query, body?.ToJsonString(), ct).ConfigureAwait(false);
        JsonObject? said = null;
        try
        {
            said = JsonNode.Parse(reply.Json) as JsonObject;
        }
        catch (JsonException)
        {
            // Handled just below.
        }

        if (reply.Status is >= 200 and < 300 && said != null)
        {
            return said;
        }

        var message = Or(Str(said?["error"]), "Le serveur de demandes a répondu par une erreur (" + reply.Status + ").");
        throw reply.Problem is { } problem && who.IsAdmin
            ? new AskFailure(problem.Title, true, problem.Why, problem.Fix)
            : new AskFailure(message, Yes(said?["panne"]));
    }

    private static async Task<JsonObject> Optional(Task<JsonObject> call)
    {
        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (AskFailure)
        {
            return [];
        }
    }

    /// <summary>A title read a moment ago is not read again for each choice made in the form.</summary>
    private async Task<JsonObject> DetailsAsync(AppPerson who, string type, string id, CancellationToken ct)
    {
        var key = $"{who.Id:N}/{type}/{id}";
        if (_titles.TryGetValue(key, out var known) && known.Until > DateTime.UtcNow)
        {
            return known.Title;
        }

        var title = await AskAsync(who, "GET", $"details/{type}/{id}", string.Empty, null, ct).ConfigureAwait(false);
        if (_titles.Count >= MaxCached)
        {
            _titles.Clear();
        }

        _titles[key] = (DateTime.UtcNow + CacheFor, title);
        return title;
    }

    private sealed record Here(Dictionary<string, string> Movies, Dictionary<string, string> Series)
    {
        public string? Find(JsonObject m) => Find(Str(m["media_type"]), Str(m["tmdb_id"]));

        public string? Find(string type, string id) => (type == "tv" ? Series : Movies).GetValueOrDefault(id);
    }

    private Here Locate(AppPerson who, IEnumerable<JsonObject> list)
    {
        var all = list.ToList();
        string[] Ids(string type) => [.. all.Where(m => Str(m["media_type"]) == type).Select(m => Str(m["tmdb_id"])).Where(IsId).Distinct().Take(LibraryLookup.MaxIds)];
        return new Here(_library.Find(who.Id, BaseItemKind.Movie, Ids("movie")), _library.Find(who.Id, BaseItemKind.Series, Ids("tv")));
    }

    // ---- Blocks ------------------------------------------------------------

    private static JsonObject Page(string title, params JsonObject?[] blocks) => new()
    {
        ["title"] = title, ["blocks"] = new JsonArray([.. blocks.Where(b => b != null)])
    };

    private static JsonObject Empty(string text, string? title = null) =>
        Trim(new JsonObject { ["type"] = "empty", ["title"] = title, ["text"] = text });

    private static JsonObject Notice(string tone, string icon, string text) =>
        new() { ["type"] = "notice", ["tone"] = tone, ["icon"] = icon, ["text"] = text };

    private static JsonObject Button(string label, string? icon, JsonObject action, bool primary) =>
        Trim(new JsonObject { ["label"] = label, ["icon"] = icon, ["primary"] = primary, ["action"] = action });

    private static JsonObject Option(string value, string label, string? hint = null, string? help = null) =>
        Trim(new JsonObject { ["value"] = value, ["label"] = label, ["hint"] = hint, ["help"] = help });

    private static JsonObject Open(string page) => new() { ["type"] = "open", ["page"] = page };

    private static JsonObject Watch(string item) => new() { ["type"] = "item", ["id"] = item };

    private static JsonObject Do(string name, string? confirm = null) =>
        Trim(new JsonObject { ["type"] = "do", ["name"] = name, ["confirm"] = confirm });

    private static JsonObject Done(string message, string then) => new() { ["ok"] = true, ["message"] = message, ["then"] = then };

    private static JsonObject Refused(string message) => new() { ["ok"] = false, ["message"] = message, ["then"] = "none" };

    /// <summary>Absent rather than empty: nothing to draw. "value" stays, an empty choice is a choice.</summary>
    private static JsonObject Trim(JsonObject o)
    {
        foreach (var key in o.Where(p => p.Key != "value" && (p.Value == null || (p.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0)))
            .Select(p => p.Key).ToList())
        {
            o.Remove(key);
        }

        return o;
    }

    // ---- Reading Ask's answers ---------------------------------------------
    //
    //  Ask is another program with its own versions: a number may come as text, a field may be missing.

    /// <summary>A Fan-Kai cut has no TMDb page: it is asked for in Ask.</summary>
    private static List<JsonObject> Askable(JsonNode? list) =>
        Objects<JsonObject>(list).Where(m => Str(m["media_type"]) is "movie" or "tv" && IsId(Str(m["tmdb_id"]))).ToList();

    private static bool IsId(string id) => id.Length is > 0 and < 12 && id.All(char.IsAsciiDigit);

    private static string TitlePage(JsonObject m) => $"title/{Str(m["media_type"])}/{Str(m["tmdb_id"])}";

    private static JsonNode TmdbId(JsonObject title, string id) => Str(title["tmdb_id"]).Length > 0 ? Copy(title["tmdb_id"])! : id;

    private static JsonNode? Copy(JsonNode? n) => n?.DeepClone();

    private static IEnumerable<T> Objects<T>(JsonNode? list)
        where T : JsonNode => list is JsonArray a ? a.OfType<T>() : [];

    private static string Str(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : string.Empty;

    private static bool Yes(JsonNode? n) => n is JsonValue && Str(n) is not ("" or "false" or "0");

    private static double Number(JsonNode? n) =>
        double.TryParse(Str(n), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : 0;

    private static long Whole(JsonNode? n) => (long)Math.Clamp(Number(n), -1e15, 1e15);

    private static string Or(string text, string otherwise) => text.Length > 0 ? text : otherwise;

    private static string? Image(JsonNode? n) => Str(n) is var url && url.StartsWith("https://", StringComparison.Ordinal) ? url : null;

    private static string Year(JsonNode? n) => Str(n) is { Length: 4 } y && y.All(char.IsAsciiDigit) ? y : string.Empty;

    private static string Rating(JsonNode? n) => Number(n) > 0 ? "★ " + Str(n).Replace('.', ',') : string.Empty;

    private static string Join(params string[] parts) => string.Join(" · ", parts.Where(p => p.Length > 0));

    private static string Count(int n, string noun) => $"{n} {noun}{(n > 1 ? "s" : string.Empty)}";

    private static string Comma(double n, int decimals) => n.ToString("F" + decimals, CultureInfo.InvariantCulture).Replace('.', ',');

    private static string Size(JsonNode? n)
    {
        var bytes = Number(n);
        if (bytes <= 0)
        {
            return string.Empty;
        }

        var gb = bytes / 1073741824;
        return gb >= 1 ? Comma(gb, gb >= 100 ? 0 : 1) + " Go" : Math.Max(1, Math.Round(bytes / 1048576)).ToString(CultureInfo.InvariantCulture) + " Mo";
    }

    private static string Speed(JsonNode? mbps) => Number(mbps) > 0 ? Comma(Number(mbps) / 8, 1) + " Mo/s" : string.Empty;

    private static string Left(JsonNode? seconds)
    {
        var s = Number(seconds);
        if (s <= 0)
        {
            return string.Empty;
        }

        var min = (long)Math.Round(s / 60);
        return "encore " + (s < 60 ? "moins d'une minute" : min < 60 ? min + " min" : min >= 2880 ? Math.Round(min / 1440d) + " jours"
            : min / 60 + " h" + (min % 60 > 0 ? " " + (min % 60).ToString("00", CultureInfo.InvariantCulture) : string.Empty));
    }

    private static string Query(params (string Name, string Value)[] values) =>
        "?" + string.Join("&", values.Select(v => v.Name + "=" + Uri.EscapeDataString(v.Value)));

    // ---- Addresses ---------------------------------------------------------

    [GeneratedRegex(@"\Atrending/(movie|tv|anime)\z")]
    private static partial Regex TrendingPath();

    [GeneratedRegex(@"\Atitle/(movie|tv)/([0-9]{1,11})\z")]
    private static partial Regex TitlePath();

    [GeneratedRegex(@"\Aquality/(movie|tv)/([0-9]{1,11})\z")]
    private static partial Regex QualityPath();

    [GeneratedRegex(@"\Arequest/(movie|tv)/([0-9]{1,11})\z")]
    private static partial Regex RequestPath();

    [GeneratedRegex(@"\Afollow/(movie|tv)/([0-9]{1,11})\z")]
    private static partial Regex FollowPath();

    [GeneratedRegex(@"\Aunfollow/([0-9]{1,18})\z")]
    private static partial Regex UnfollowPath();

    [GeneratedRegex(@"\Arequests/([0-9]{1,18})/(?:(cancel|retry)|(?<2>vostfr)/([0-9]{1,4}))\z")]
    private static partial Regex ActPath();

    [GeneratedRegex(@"\Att[0-9]+\z")]
    private static partial Regex Imdb();
}
