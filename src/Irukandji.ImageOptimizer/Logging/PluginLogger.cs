using System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Irukandji.ImageOptimizer.Logging
{
    /// <summary>
    /// Thin static facade over Jellyfin's own logging pipeline.
    /// Messages land in the regular Jellyfin log (Dashboard -> Logs) instead of a private folder.
    /// </summary>
    public static class PluginLogger
    {
        private static ILogger _logger = NullLogger.Instance;

        public static void Initialize(ILogger logger)
        {
            _logger = logger ?? NullLogger.Instance;
        }

        public static void LogError(string message, Exception ex = null)
        {
            _logger.LogError(ex, "[Irukandji] {Message}", message);
        }

        public static void LogWarning(string message, Exception ex = null)
        {
            _logger.LogWarning(ex, "[Irukandji] {Message}", message);
        }

        public static void LogInfo(string message)
        {
            _logger.LogInformation("[Irukandji] {Message}", message);
        }

        public static void LogDebug(string message)
        {
            _logger.LogDebug("[Irukandji] {Message}", message);
        }
    }
}
