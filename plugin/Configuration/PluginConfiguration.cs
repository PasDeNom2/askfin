using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AskFin.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Address of the Ask server, as seen from the Jellyfin server. Sent to browsers only when it is https and AskPublicUrl is empty.</summary>
    public string AskUrl { get; set; } = string.Empty;

    /// <summary>Public address of Ask for the "manage requests" link shown to approvers, when it differs from AskUrl.</summary>
    public string AskPublicUrl { get; set; } = string.Empty;

    /// <summary>Name of the tab.</summary>
    public string TabName { get; set; } = "Demande";

    /// <summary>Show the tab in the web client, and in the applications that draw it themselves.</summary>
    public bool TabEnabled { get; set; } = true;

    /// <summary>Answer like an Overseerr server at Jellyfin's own address (/api/v1), for the apps that can use one.</summary>
    public bool SeerrEnabled { get; set; } = true;

    public string UpdateManifestUrl { get; set; } = "https://raw.githubusercontent.com/PasDeNom2/askfin/main/manifest.json";
}
