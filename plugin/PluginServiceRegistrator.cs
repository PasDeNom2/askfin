using System.Net;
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
                ConnectTimeout = TimeSpan.FromSeconds(8)
            });
        serviceCollection.AddSingleton<AskClient>();
        serviceCollection.AddSingleton<UpdateService>();
        serviceCollection.AddTransient<IStartupFilter, WebInjection>();
    }
}
