using System;
using System.Collections.Generic;
using Irukandji.ImageOptimizer.Configuration;
using Irukandji.ImageOptimizer.Logging;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Irukandji.ImageOptimizer
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public const string PluginGuid = "A8D36D61-D8B4-4B3F-8C5C-BDC3B98D7122";

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            PluginLogger.Initialize(logger);
            Configuration.Normalize();
        }

        public static Plugin Instance { get; private set; }

        public override string Name => "Irukandji Image Optimizer";

        public override string Description => "Recompresses and right-sizes Jellyfin images on the fly and in batch.";

        public override Guid Id => Guid.Parse(PluginGuid);

        public override void UpdateConfiguration(BasePluginConfiguration configuration)
        {
            if (configuration is PluginConfiguration cfg)
            {
                cfg.Normalize();
            }

            base.UpdateConfiguration(configuration);
            Middleware.TrickplayCache.Clear();
        }

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "ImageOptimizer",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                    EnableInMainMenu = Configuration.EnableInSidebar,
                    MenuSection = "server",
                    MenuIcon = "photo",
                    DisplayName = "Irukandji Image Optimizer"
                }
            };
        }
    }
}
