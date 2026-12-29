using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>
/// What the tab may ask of the Ask server. Everything else (approvals, settings, users, library...) stays out of
/// reach through Jellyfin, whatever the role of the user in Ask.
/// </summary>
public static class AskRoutes
{
    private static readonly (string Method, Regex Path)[] Allowed =
    [
        ("GET", Rx("api/me")),
        ("GET", Rx("api/requests")),
        ("GET", Rx("api/requests/[0-9]+")),
        ("GET", Rx("api/requests/[0-9]+/progress")),
        ("GET", Rx("api/media-status")),
        ("GET", Rx("api/cloche")),
        ("POST", Rx("api/cloche/vues")),
        ("GET", Rx("api/couverture")),
        ("GET", Rx("api/subscriptions")),
        ("GET", Rx("search")),
        ("GET", Rx("trending/(movie|tv|anime)")),
        ("GET", Rx("details/(movie|tv)/[0-9]+")),
        ("POST", Rx("qualities/(tt[0-9]+)?")),
        ("POST", Rx("api/requests")),
        ("POST", Rx("api/requests/[0-9]+/(cancel|retry|vostfr)")),
        ("POST", Rx("api/subscriptions")),
        ("DELETE", Rx("api/subscriptions/[0-9]+"))
    ];

    public static bool IsAllowed(string method, string path) =>
        Allowed.Any(r => string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase) && r.Path.IsMatch(path));

    private static Regex Rx(string pattern) => new("\\A" + pattern + "\\z", RegexOptions.CultureInvariant);
}
