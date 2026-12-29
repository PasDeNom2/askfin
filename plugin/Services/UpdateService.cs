using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Common.Updates;
using MediaBrowser.Model.Updates;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>
/// Checks the AskFin plugin manifest on GitHub for a newer compatible version and installs it through
/// Jellyfin's own installer (same path as Dashboard -> Plugins: targetAbi and MD5 checksum are verified).
/// A Jellyfin restart is then needed to load the new version.
/// </summary>
public class UpdateService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    private readonly IInstallationManager _installer;
    private readonly IApplicationHost _appHost;
    private readonly IHttpClientFactory _factory;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private InstallationInfo? _latest;
    private UpdateInfo? _cached;
    private bool _installed;

    public UpdateService(IInstallationManager installer, IApplicationHost appHost, IHttpClientFactory factory, ILogger<UpdateService> logger)
    {
        _installer = installer;
        _appHost = appHost;
        _factory = factory;
        _logger = logger;
    }

    public static Version CurrentVersion => Plugin.Instance?.Version ?? typeof(Plugin).Assembly.GetName().Version ?? new Version(0, 0);

    public async Task<UpdateInfo> CheckAsync(bool force, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && _cached?.CheckedUtc != null && DateTime.UtcNow - _cached.CheckedUtc.Value < CacheFor)
            {
                return _cached;
            }

            var result = new UpdateInfo
            {
                Current = CurrentVersion.ToString(),
                CheckedUtc = DateTime.UtcNow,
                Installed = _installed,
                RestartRequired = _installed || _appHost.HasPendingRestart
            };

            var url = Plugin.Instance?.Configuration.UpdateManifestUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                result.Error = "Il manque l'adresse des mises à jour.";
                return _cached = result;
            }

            // Jellyfin reads an unreachable manifest as an empty one: without this, a broken address says "up to date".
            result.Error = await ExplainAsync(url.Trim(), ct).ConfigureAwait(false);
            if (result.Error.Length > 0)
            {
                return _cached = result;
            }

            try
            {
                var packages = await _installer.GetPackages("AskFin", url.Trim(), true, ct).ConfigureAwait(false);
                var newest = _installer
                    .GetCompatibleVersions(packages, "AskFin", Plugin.PluginGuid, null, null)
                    .Where(v => v.Version > CurrentVersion)
                    .OrderByDescending(v => v.Version)
                    .FirstOrDefault();

                _latest = newest;
                result.Latest = newest?.Version.ToString() ?? CurrentVersion.ToString();
                result.UpdateAvailable = newest != null && !_installed;
                result.Changelog = newest?.Changelog ?? string.Empty;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "AskFin update check failed ({Url})", url);
                result.Error = ex.Message;
            }

            return _cached = result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Why the manifest cannot be used, or an empty text when it can.</summary>
    private async Task<string> ExplainAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return "L'adresse des mises à jour doit commencer par https://.";
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await _factory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default).GetAsync(uri, limit.Token).ConfigureAwait(false);
            if ((int)response.StatusCode == 404)
            {
                return "Rien à cette adresse (erreur 404). Le dépôt GitHub est sans doute privé : Jellyfin ne peut lire les mises à jour que d'un dépôt public.";
            }

            if (!response.IsSuccessStatusCode)
            {
                return $"Le site des mises à jour répond par une erreur ({(int)response.StatusCode}). Réessaie plus tard.";
            }

            using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
            return doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array ? "Cette adresse ne mène pas à une liste de mises à jour."
                : doc.RootElement.GetArrayLength() == 0 ? "Aucune version n'est encore publiée."
                : string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            return "Cette adresse ne mène pas à une liste de mises à jour.";
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("AskFin update manifest unreachable ({Url}): {Error}", url, ex.Message);
            return $"Le serveur Jellyfin n'arrive pas à joindre {uri.Host}. Vérifie sa connexion à Internet.";
        }
    }

    public async Task<UpdateInfo> InstallAsync(CancellationToken ct)
    {
        var info = await CheckAsync(force: true, ct).ConfigureAwait(false);
        if (!info.UpdateAvailable || _latest == null)
        {
            return info;
        }

        if (!Uri.TryCreate(_latest.SourceUrl, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps)
        {
            info.Error = "Installation refusée : le fichier de mise à jour n'est pas servi en https.";
            return info;
        }

        try
        {
            _logger.LogInformation("AskFin installing update {Version} from {Url}", _latest.Version, _latest.SourceUrl);
            await _installer.InstallPackage(_latest, ct).ConfigureAwait(false);
            _installed = true;
            _appHost.NotifyPendingRestart();
            info.Installed = true;
            info.UpdateAvailable = false;
            info.RestartRequired = true;
            _cached = info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "AskFin update install failed");
            info.Error = ex.Message;
        }

        return info;
    }
}

public class UpdateInfo
{
    public string Current { get; set; } = string.Empty;

    public string Latest { get; set; } = string.Empty;

    public bool UpdateAvailable { get; set; }

    public bool Installed { get; set; }

    public bool RestartRequired { get; set; }

    public string Changelog { get; set; } = string.Empty;

    public string Error { get; set; } = string.Empty;

    public DateTime? CheckedUtc { get; set; }
}
