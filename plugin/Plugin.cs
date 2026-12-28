using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.AskFin.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.AskFin;

/// <summary>
/// Main AskFin Jellyfin plugin entrypoint.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginGuid = Guid.Parse("c2e8d1a4-93b7-4f06-8d5e-6b1f0a7c4e29");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        EnsurePluginImage();
    }

    /// <summary>File name of the plugin image, next to the DLL (meta.json "imagePath").</summary>
    public const string ImageFileName = "thumb.png";

    /// <summary>
    /// Writes the plugin image next to the DLL when it is missing (manual installs that only copied the DLL),
    /// so Dashboard -> Plugins shows the AskFin image instead of a blank card.
    /// </summary>
    private void EnsurePluginImage()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(AssemblyFilePath);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            var target = System.IO.Path.Combine(dir, ImageFileName);
            if (System.IO.File.Exists(target))
            {
                return;
            }

            using var res = GetType().Assembly.GetManifestResourceStream(GetType().Namespace + ".Images." + ImageFileName);
            if (res == null)
            {
                return;
            }

            using var file = System.IO.File.Create(target);
            res.CopyTo(file);
        }
        catch
        {
            // Read-only plugin folder: the image is cosmetic, never block loading.
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "AskFin";

    public override Guid Id => PluginGuid;

    public override string Description =>
        "Adds a request tab to Jellyfin, backed by your Ask (Beflix) server.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "AskFin",
                // Listed in the dashboard menu under Plugins, with its own icon (Material icon name).
                EnableInMainMenu = true,
                MenuIcon = "playlist_add",
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace)
            }
        ];
    }
}
