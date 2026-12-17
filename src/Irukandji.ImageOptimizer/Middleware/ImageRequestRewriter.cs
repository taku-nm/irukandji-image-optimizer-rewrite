using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Irukandji.ImageOptimizer.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Irukandji.ImageOptimizer.Middleware
{
    /// <summary>
    /// Classifies incoming requests and rewrites the query string of Jellyfin image requests.
    ///
    /// Jellyfin already resizes, re-encodes (WebP when the client accepts it) and disk-caches every image
    /// it serves, keyed on the query parameters. So the cheapest, highest-quality way to make images
    /// smaller is to lower <c>quality</c> and cap the size parameters *before* the request reaches
    /// Jellyfin: no second decode/encode, no extra generation loss, no extra memory cache.
    /// </summary>
    public static class ImageRequestRewriter
    {
        private static readonly string[] SizeParams = { "maxWidth", "maxHeight", "fillWidth", "fillHeight", "width", "height" };

        // Optional BaseUrl prefix, then one of Jellyfin's GET image routes (see Jellyfin.Api ImageController).
        private static readonly Regex ImageGetPath = new Regex(
            @"/(?:Items|Artists|Genres|MusicGenres|Persons|Studios|Users)/[^/]+/Images/[^/]+(?:/[^/]*)*$|/UserImage$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // Legacy route: /Items/{id}/Images/{type}/{index}/{tag}/{format}/{maxWidth}/{maxHeight}/{percentPlayed}/{unplayedCount}
        // carries its size in the path, so only quality is rewritten there.
        private static readonly Regex LegacySizedPath = new Regex(
            @"/Items/[^/]+/Images/[^/]+/\d+/[^/]+/[^/]+/\d+/\d+/",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex ImageUploadPath = new Regex(
            @"/(?:Users|Items)/[^/]+/Images/[^/]+(?:/\d+)?$|/UserImage$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // GET /Items/{id}/Download, keeping any BaseUrl prefix. The web client's photo viewer loads photos through it.
        private static readonly Regex DownloadPath = new Regex(
            @"^(?<prefix>.*)/Items/(?<id>[^/]+)/Download$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex TrickplayTilePath = new Regex(
            @"/Videos/[^/]+/Trickplay/\d+/\d+\.jpg$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static bool IsImageGet(string method, string path) =>
            (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) && ImageGetPath.IsMatch(path ?? string.Empty);

        public static bool IsImageUpload(string method, string path) =>
            HttpMethods.IsPost(method) && ImageUploadPath.IsMatch(path ?? string.Empty);

        public static bool IsUserImageUpload(string path) =>
            (path ?? string.Empty).EndsWith("/UserImage", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(path ?? string.Empty, @"/Users/[^/]+/Images/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool IsTrickplayTile(string method, string path) =>
            HttpMethods.IsGet(method) && TrickplayTilePath.IsMatch(path ?? string.Empty);

        /// <summary>
        /// Phones and tablets get the mobile profile. TVs and set-top boxes often run Android too,
        /// but have big screens, so they are explicitly excluded.
        /// </summary>
        public static bool IsMobileUserAgent(string userAgent)
        {
            if (string.IsNullOrEmpty(userAgent))
            {
                return false;
            }

            string[] bigScreens = { "Android TV", "AndroidTV", "GoogleTV", "SmartTV", "SMART-TV", "BRAVIA", "AFT", "Tizen", "Web0S", "webOS", "CrKey", "Roku", "AppleTV", "tvOS", "Xbox", "PlayStation" };
            foreach (var marker in bigScreens)
            {
                if (userAgent.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return userAgent.Contains("Mobile", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsMobileRequest(HttpRequest request, PluginConfiguration config)
        {
            if (!config.EnableClientProfiling)
            {
                return false;
            }

            if (request.Query.TryGetValue("forceMobileProfile", out var fm)
                && string.Equals(fm.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return IsMobileUserAgent(request.Headers.UserAgent.ToString());
        }

        public static bool AcceptsWebp(HttpRequest request)
        {
            return request.Headers.Accept.ToString().Contains("image/webp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Query["accept"].ToString(), "webp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// jellyfin-web's photo viewer loads a photo through <c>/Items/{id}/Download</c> (the original file) whenever the
        /// user may download. The viewer's download button uses the very same URL, so the two are told apart by
        /// <c>Sec-Fetch-Dest</c>: the browser sends <c>image</c> only when the URL is loaded as an image.
        /// Only then, and only for photos, the request is pointed at <c>/Items/{id}/Images/Primary</c> with the usual caps.
        /// Images/Primary is anonymous in Jellyfin, so this widens no access. The original query (with its api_key)
        /// is dropped.
        /// </summary>
        /// <returns>True when the request should be rewritten to <paramref name="newPath"/> + <paramref name="newQuery"/>.</returns>
        public static bool TryRewritePhotoViewerDownload(
            string method,
            string path,
            IHeaderDictionary headers,
            IQueryCollection query,
            Func<Guid, bool> isPhoto,
            bool acceptsWebp,
            bool isMobile,
            PluginConfiguration config,
            out string newPath,
            out QueryString newQuery)
        {
            newPath = null;
            newQuery = QueryString.Empty;

            if (config == null
                || !config.EnableOnTheFlyTranscoding
                || !config.OptimizePhotoViewer
                || !HttpMethods.IsGet(method))
            {
                return false;
            }

            var match = DownloadPath.Match(path ?? string.Empty);
            if (!match.Success)
            {
                return false;
            }

            if (!string.Equals(headers?["Sec-Fetch-Dest"].ToString(), "image", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (query != null
                && query.TryGetValue("bypassOptimizer", out var bypass)
                && string.Equals(bypass.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Guid.TryParse(match.Groups["id"].Value, out var itemId) || isPhoto == null || !isPhoto(itemId))
            {
                return false;
            }

            string imagePath = match.Groups["prefix"].Value + "/Items/" + match.Groups["id"].Value + "/Images/Primary";
            var rewritten = RewriteQuery(imagePath, new QueryCollection(), acceptsWebp, isMobile, config);

            newPath = imagePath;
            newQuery = rewritten ?? QueryString.Empty;
            return true;
        }

        /// <summary>
        /// Builds the rewritten query for an image GET. Returns null when nothing needs to change.
        /// </summary>
        public static QueryString? RewriteQuery(
            string path,
            IQueryCollection query,
            bool acceptsWebp,
            bool isMobile,
            PluginConfiguration config)
        {
            if (query.TryGetValue("bypassOptimizer", out var bypass)
                && string.Equals(bypass.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var values = query.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            bool changed = false;

            // --- Quality ---
            string explicitFormat = values.TryGetValue("format", out var f) ? f.ToString() : null;
            bool outputIsPng = string.Equals(explicitFormat, "png", StringComparison.OrdinalIgnoreCase);
            bool outputIsWebp = string.Equals(explicitFormat, "webp", StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(explicitFormat) && acceptsWebp);

            if (!outputIsPng)
            {
                int target = outputIsWebp
                    ? (isMobile ? config.MobileWebpQuality : config.WebpQuality)
                    : (isMobile ? config.MobileJpegQuality : config.JpegQuality);

                // Jellyfin treats a missing quality as 100.
                int requested = 100;
                if (values.TryGetValue("quality", out var q) && int.TryParse(q.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedQ))
                {
                    requested = parsedQ;
                }

                int effective = Math.Clamp(Math.Min(requested, target), 1, 100);
                if (effective != requested || !values.ContainsKey("quality"))
                {
                    values["quality"] = effective.ToString(CultureInfo.InvariantCulture);
                    changed = true;
                }
            }

            // --- Dimensions ---
            int maxDim = isMobile ? config.MobileMaxDimension : config.MaxClientDimension;
            if (maxDim > 0 && !LegacySizedPath.IsMatch(path ?? string.Empty))
            {
                var present = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in SizeParams)
                {
                    if (values.TryGetValue(name, out var raw)
                        && int.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                        && v > 0)
                    {
                        present[name] = v;
                    }
                }

                if (present.Count == 0)
                {
                    values["maxWidth"] = maxDim.ToString(CultureInfo.InvariantCulture);
                    values["maxHeight"] = maxDim.ToString(CultureInfo.InvariantCulture);
                    changed = true;
                }
                else
                {
                    int largest = present.Values.Max();
                    if (largest > maxDim)
                    {
                        // Scale every size parameter by the same factor so crop/fill ratios survive.
                        double factor = (double)maxDim / largest;
                        foreach (var kv in present)
                        {
                            int scaled = Math.Max(1, (int)Math.Round(kv.Value * factor));
                            values[kv.Key] = scaled.ToString(CultureInfo.InvariantCulture);
                        }

                        changed = true;
                    }
                }
            }

            if (!changed)
            {
                return null;
            }

            return QueryString.Create(values.Select(kv => new KeyValuePair<string, StringValues>(kv.Key, kv.Value)));
        }
    }
}
