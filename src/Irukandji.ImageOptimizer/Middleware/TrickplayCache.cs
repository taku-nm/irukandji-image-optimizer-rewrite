using System;
using Microsoft.Extensions.Caching.Memory;

namespace Irukandji.ImageOptimizer.Middleware
{
    /// <summary>
    /// Bounded in-memory cache for recompressed trickplay tiles. Entries are validated against the
    /// source file's Last-Modified/Content-Length, so regenerated trickplay is never served stale.
    /// </summary>
    public static class TrickplayCache
    {
        private const long SizeLimitBytes = 128L * 1024 * 1024;

        private static readonly MemoryCache _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = SizeLimitBytes });

        public sealed class Entry
        {
            /// <summary>Optimised bytes, or null when recompression did not help (serve the original).</summary>
            public byte[] Data { get; init; }

            public string ContentType { get; init; }

            public string SourceValidator { get; init; }
        }

        public static bool TryGet(string key, string validator, out Entry entry)
        {
            if (_cache.TryGetValue(key, out entry) && entry.SourceValidator == validator)
            {
                return true;
            }

            entry = null;
            return false;
        }

        public static void Set(string key, Entry entry)
        {
            var options = new MemoryCacheEntryOptions()
                .SetSize(Math.Max(64, entry.Data?.Length ?? 0))
                .SetSlidingExpiration(TimeSpan.FromHours(12));
            _cache.Set(key, entry, options);
        }

        /// <summary>Drop everything, e.g. after a settings change.</summary>
        public static void Clear() => _cache.Compact(1.0);
    }
}
