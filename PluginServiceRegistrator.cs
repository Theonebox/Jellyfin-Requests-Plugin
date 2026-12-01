using Jellyfin.Plugin.Requests.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Requests;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IStartupFilter, NavigationStartupFilter>();
        serviceCollection.AddSingleton<TrendingService>();
        serviceCollection.AddSingleton<DeezerService>();
        serviceCollection.AddSingleton<MusicBrainzService>();
        serviceCollection.AddSingleton<SeasonService>();
    }
}
