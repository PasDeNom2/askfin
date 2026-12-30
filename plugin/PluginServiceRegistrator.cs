using System.Net;
using System.Net.Security;
using Jellyfin.Plugin.AskFin.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AskFin;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient(AskClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(100))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // One Ask session per Jellyfin user: cookies are handled by AskClient, never shared by the handler.
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                // Ask closes an idle connection after two seconds: one kept longer would fail on its next use.
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(1),
                SslOptions = new SslClientAuthenticationOptions
                {
                    // No authority certifies a private IP: there, https is worth what http is, and http is accepted.
                    RemoteCertificateValidationCallback = (sender, _, _, errors) =>
                        errors == SslPolicyErrors.None || (sender is SslStream s && AskAddress.IsPrivateIp(s.TargetHostName))
                }
            });
        serviceCollection.AddSingleton<AskClient>();
        serviceCollection.AddSingleton<AskTester>();
        serviceCollection.AddSingleton<LibraryLookup>();
        serviceCollection.AddSingleton<UpdateService>();
        serviceCollection.AddSingleton<AppPages>();
        serviceCollection.AddTransient<IStartupFilter, WebInjection>();
    }
}
