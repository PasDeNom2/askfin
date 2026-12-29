using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>
/// What a user can already watch in this Jellyfin, by TMDb id. Jellyfin itself is asked, not Ask: it also knows the
/// titles another plugin brings from other servers (MergerFin), and what each user is allowed to see.
/// </summary>
public class LibraryLookup
{
    public const int MaxIds = 200;

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;

    public LibraryLookup(ILibraryManager library, IUserManager users)
    {
        _library = library;
        _users = users;
    }

    /// <summary>TMDb id → Jellyfin item id, for the titles this user can open.</summary>
    public Dictionary<string, string> Find(Guid userId, BaseItemKind kind, string[] tmdbIds)
    {
        var found = new Dictionary<string, string>();
        var user = _users.GetUserById(userId);
        if (user == null || tmdbIds.Length == 0)
        {
            return found;
        }

        var items = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [kind],
            HasAnyProviderIds = new Dictionary<string, string[]> { [nameof(MetadataProvider.Tmdb)] = tmdbIds },
            IsVirtualItem = false,
            CollapseBoxSetItems = false,
            Recursive = true
        });
        foreach (var item in items)
        {
            if (item.GetProviderId(MetadataProvider.Tmdb) is { Length: > 0 } id)
            {
                found.TryAdd(id, item.Id.ToString("N"));
            }
        }

        return found;
    }

    /// <summary>Season number → how many of its episodes this user can watch, all copies of the series together.</summary>
    public Dictionary<int, int> Seasons(Guid userId, string tmdbId)
    {
        var user = _users.GetUserById(userId);
        if (user == null)
        {
            return [];
        }

        var series = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Series],
            HasAnyProviderIds = new Dictionary<string, string[]> { [nameof(MetadataProvider.Tmdb)] = [tmdbId] },
            Recursive = true
        });
        if (series.Count == 0)
        {
            return [];
        }

        return _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = series.Select(s => s.Id).ToArray(),
            IsVirtualItem = false,
            Recursive = true
        })
            .OfType<Episode>()
            .Where(e => e.ParentIndexNumber is > 0 && e.IndexNumber != null)
            // One file may hold several episodes, and one episode may have several files.
            .SelectMany(e => Enumerable.Range(e.IndexNumber!.Value, Math.Clamp((e.IndexNumberEnd ?? e.IndexNumber.Value) - e.IndexNumber.Value + 1, 1, 50))
                .Select(n => (Season: e.ParentIndexNumber!.Value, Number: n)))
            .Distinct()
            .GroupBy(e => e.Season)
            .ToDictionary(g => g.Key, g => g.Count());
    }
}
