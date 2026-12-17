using System;
using Irukandji.ImageOptimizer.Logging;
using Irukandji.ImageOptimizer.Middleware;
using Irukandji.ImageOptimizer.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Irukandji.ImageOptimizer
{
    public class PluginServiceRegistrator : IPluginServiceRegistrator
    {
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            try
            {
                serviceCollection.AddSingleton<ImageOptimizerService>();
                serviceCollection.AddSingleton<IStartupFilter, ImageOptimizerStartupFilter>();
                serviceCollection.AddTransient<ImageOptimizationHandler>();

                // Only Jellyfin's default client (used by ProviderManager to download artwork),
                // not every HttpClient in the process.
                serviceCollection.Configure<HttpClientFactoryOptions>(NamedClient.Default, options =>
                {
                    options.HttpMessageHandlerBuilderActions.Add(builder =>
                    {
                        builder.AdditionalHandlers.Add(builder.Services.GetRequiredService<ImageOptimizationHandler>());
                    });
                });

                ImageOptimizerService.SetInitializationSuccess();
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Initialization registration failed", ex);
                ImageOptimizerService.SetInitializationError(ex.Message);
            }
        }
    }
}
