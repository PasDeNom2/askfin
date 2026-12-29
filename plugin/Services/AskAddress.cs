using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>Reads an address the way people type or paste it.</summary>
public static class AskAddress
{
    public static Uri? ParseBase(string? url) =>
        Uri.TryCreate((url ?? string.Empty).Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) && IsWeb(uri) ? uri : null;

    /// <summary>The addresses to try, the likeliest first. Empty when the text is not an address.</summary>
    public static IReadOnlyList<Uri> Candidates(string? typed)
    {
        var text = (typed ?? string.Empty).Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
        {
            return [];
        }

        if (text.Contains("://", StringComparison.Ordinal))
        {
            return Clean(text) is { } exact ? WithUsualPort(exact) : [];
        }

        // "ask.example.org" is a public site, "192.168.1.10:5000" or "beflix:5000" a local one.
        if (Clean("http://" + text) is not { } http || Clean("https://" + text) is not { } https)
        {
            return [];
        }

        var local = !http.IsDefaultPort || IPAddress.TryParse(http.Host.Trim('[', ']'), out _) || !http.Host.Contains('.', StringComparison.Ordinal)
            || http.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || http.Host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase);
        return local ? [.. WithUsualPort(http), https] : [https, http];
    }

    /// <summary>An address of the home network: never reachable from, nor certified by, the outside.</summary>
    public static bool IsPrivateIp(string host)
    {
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal;
        }

        // 100.64/10 is what Tailscale gives out.
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    /// <summary>A private IP typed without its port: Ask listens on 5000 unless told otherwise.</summary>
    private static IReadOnlyList<Uri> WithUsualPort(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp && uri.IsDefaultPort && IsPrivateIp(uri.Host)
            ? [uri, new UriBuilder(uri) { Port = 5000 }.Uri]
            : [uri];

    private static Uri? Clean(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !IsWeb(uri) || uri.Host.Length == 0)
        {
            return null;
        }

        // The address of the sign-in page, pasted from the browser, is the address of the site.
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/login", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/login".Length];
        }

        return new Uri(uri.GetLeftPart(UriPartial.Scheme) + uri.Authority + path.TrimEnd('/') + "/");
    }

    private static bool IsWeb(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
}
