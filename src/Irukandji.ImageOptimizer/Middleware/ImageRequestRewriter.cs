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

        // Big-screen devices: TVs, set-top boxes, streaming sticks, consoles. Several of them say "Android" too,
        // so this is checked before the mobile markers.
        private static readonly Regex TvUserAgent = new Regex(
            @"Web0S|webOS|SmartTV|SMART-TV|Tizen|HbbTV|BRAVIA|\bAFT[A-Z]|Android ?TV|GoogleTV|CrKey|Roku|AppleTV|tvOS|Xbox|PlayStation",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>TVs, set-top boxes and consoles (checked before the mobile markers).</summary>
        public static bool IsTvUserAgent(string userAgent) =>
            !string.IsNullOrEmpty(userAgent) && TvUserAgent.IsMatch(userAgent);

        /// <summary>Phones and tablets. TV user agents never count as mobile, even when they say "Android".</summary>
        public static bool IsMobileUserAgent(string userAgent)
        {
            if (string.IsNullOrEmpty(userAgent) || IsTvUserAgent(userAgent))
            {
                return false;
            }

            return userAgent.Contains("Mobile", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
                || userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase);
        }

        public static ClientProfile GetClientProfile(string userAgent, IQueryCollection query, PluginConfiguration config)
        {
            if (config == null || !config.EnableClientProfiling)
            {
                return ClientProfile.Desktop;
            }

            if (IsTrue(query, "forceTvProfile"))
            {
                return ClientProfile.Tv;
            }

            if (IsTrue(query, "forceMobileProfile"))
            {
                return ClientProfile.Mobile;
            }

            if (IsTvUserAgent(userAgent))
            {
                return ClientProfile.Tv;
            }

            return IsMobileUserAgent(userAgent) ? ClientProfile.Mobile : ClientProfile.Desktop;
        }

        public static ClientProfile GetClientProfile(HttpRequest request, PluginConfiguration config) =>
            GetClientProfile(request.Headers.UserAgent.ToString(), request.Query, config);

        /// <summary>The size box and qualities for a profile. A box side of 0 means "no cap on that side".</summary>
        public static ProfileLimits GetLimits(ClientProfile profile, PluginConfiguration config) => profile switch
        {
            ClientProfile.Tv => new ProfileLimits(config.TvMaxWidth, config.TvMaxHeight, config.TvJpegQuality, config.TvWebpQuality),
            ClientProfile.Mobile => new ProfileLimits(config.MobileMaxDimension, config.MobileMaxDimension, config.MobileJpegQuality, config.MobileWebpQuality),
            _ => new ProfileLimits(config.MaxClientDimension, config.MaxClientDimension, config.JpegQuality, config.WebpQuality)
        };

        public static bool AcceptsWebp(HttpRequest request)
        {
            return request.Headers.Accept.ToString().Contains("image/webp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Query["accept"].ToString(), "webp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True for the Accept header a browser sends when it loads a URL as an image (<c>&lt;img&gt;</c>, CSS):
        /// the first media type listed is <c>image/…</c> and <c>text/html</c> appears nowhere.
        /// Chrome <c>image/avif,image/webp,…,*/*;q=0.8</c>, Firefox <c>image/avif,image/webp,*/*</c>, Safari <c>image/webp,…</c> match.
        /// <c>*/*</c> (fetch, curl, most apps), navigations and downloads (<c>text/html,…</c>), and Java's default
        /// (<c>text/html, image/gif, …</c>) do not.
        /// </summary>
        public static bool IsImageAccept(string accept)
        {
            if (string.IsNullOrWhiteSpace(accept) || accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string first = accept.Split(',', 2)[0].Split(';', 2)[0].Trim();
            return first.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// jellyfin-web's photo viewer loads a photo through <c>/Items/{id}/Download</c> (the original file) whenever the
        /// user may download. The viewer's download button, and any app or script that fetches that URL, uses the very same
        /// URL, so image loads are told apart by the request headers:
        /// <list type="bullet">
        /// <item><c>Sec-Fetch-Dest</c> present: only <c>image</c> counts (as in 2.0.1.0, token or not).</item>
        /// <item><c>Sec-Fetch-Dest</c> absent (browsers omit it on plain-HTTP origins, e.g. a TV app on the LAN): an image
        /// <c>Accept</c> header counts, but only for requests that carry a valid Jellyfin token, so anonymous access stays
        /// exactly as it was. The token check is left to the caller (<see cref="PhotoViewerDecision.RewriteIfAuthenticated"/>).</item>
        /// </list>
        /// Matching photo requests are pointed at <c>/Items/{id}/Images/Primary</c> with the profile's caps; the original
        /// query (with its token) is dropped.
        /// </summary>
        public static PhotoViewerDecision DecidePhotoViewerDownload(
            string method,
            string path,
            IHeaderDictionary headers,
            IQueryCollection query,
            Func<Guid, bool> isPhoto,
            bool acceptsWebp,
            ClientProfile profile,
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
                return PhotoViewerDecision.None;
            }

            var match = DownloadPath.Match(path ?? string.Empty);
            if (!match.Success)
            {
                return PhotoViewerDecision.None;
            }

            PhotoViewerDecision decision;
            string fetchDest = headers?["Sec-Fetch-Dest"].ToString();
            if (!string.IsNullOrEmpty(fetchDest))
            {
                if (!string.Equals(fetchDest, "image", StringComparison.OrdinalIgnoreCase))
                {
                    return PhotoViewerDecision.None;
                }

                decision = PhotoViewerDecision.Rewrite;
            }
            else if (IsImageAccept(headers?["Accept"].ToString()))
            {
                decision = PhotoViewerDecision.RewriteIfAuthenticated;
            }
            else
            {
                return PhotoViewerDecision.None;
            }

            if (IsTrue(query, "bypassOptimizer"))
            {
                return PhotoViewerDecision.None;
            }

            if (!Guid.TryParse(match.Groups["id"].Value, out var itemId) || isPhoto == null || !isPhoto(itemId))
            {
                return PhotoViewerDecision.None;
            }

            string imagePath = match.Groups["prefix"].Value + "/Items/" + match.Groups["id"].Value + "/Images/Primary";

            var baseQuery = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
            if (profile == ClientProfile.Tv && config.TvPreferJpeg)
            {
                baseQuery["format"] = "jpg";
            }

            var rewritten = RewriteQuery(imagePath, new QueryCollection(baseQuery), acceptsWebp, profile, config);

            newPath = imagePath;
            newQuery = rewritten ?? QueryString.Create(baseQuery);
            return decision;
        }

        /// <summary>
        /// Builds the rewritten query for an image GET. Returns null when nothing needs to change.
        /// </summary>
        public static QueryString? RewriteQuery(
            string path,
            IQueryCollection query,
            bool acceptsWebp,
            ClientProfile profile,
            PluginConfiguration config)
        {
            if (IsTrue(query, "bypassOptimizer"))
            {
                return null;
            }

            var limits = GetLimits(profile, config);
            var values = query.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            bool changed = false;

            // --- Quality ---
            string explicitFormat = values.TryGetValue("format", out var f) ? f.ToString() : null;
            bool outputIsPng = string.Equals(explicitFormat, "png", StringComparison.OrdinalIgnoreCase);
            bool outputIsWebp = string.Equals(explicitFormat, "webp", StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(explicitFormat) && acceptsWebp);

            if (!outputIsPng)
            {
                int target = outputIsWebp ? limits.WebpQuality : limits.JpegQuality;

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

            // --- Dimensions: fit inside the profile's box (MaxWidth x MaxHeight), never upscale ---
            if ((limits.MaxWidth > 0 || limits.MaxHeight > 0) && !LegacySizedPath.IsMatch(path ?? string.Empty))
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
                    if (limits.MaxWidth > 0)
                    {
                        values["maxWidth"] = limits.MaxWidth.ToString(CultureInfo.InvariantCulture);
                    }

                    if (limits.MaxHeight > 0)
                    {
                        values["maxHeight"] = limits.MaxHeight.ToString(CultureInfo.InvariantCulture);
                    }

                    changed = true;
                }
                else
                {
                    // One factor for every size parameter, so crop/fill ratios survive.
                    double factor = 1.0;
                    foreach (var kv in present)
                    {
                        int limit = IsHeightParam(kv.Key) ? limits.MaxHeight : limits.MaxWidth;
                        if (limit > 0 && kv.Value > limit)
                        {
                            factor = Math.Min(factor, (double)limit / kv.Value);
                        }
                    }

                    if (factor < 1.0)
                    {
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

        private static bool IsHeightParam(string name) =>
            name.Equals("maxHeight", StringComparison.OrdinalIgnoreCase)
            || name.Equals("fillHeight", StringComparison.OrdinalIgnoreCase)
            || name.Equals("height", StringComparison.OrdinalIgnoreCase);

        private static bool IsTrue(IQueryCollection query, string name) =>
            query != null
            && query.TryGetValue(name, out var v)
            && string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Which caps a request gets.</summary>
    public enum ClientProfile
    {
        Desktop,
        Mobile,
        Tv
    }

    /// <summary>Box to fit inside (0 = no cap on that side) and output qualities for one profile.</summary>
    public readonly record struct ProfileLimits(int MaxWidth, int MaxHeight, int JpegQuality, int WebpQuality);

    public enum PhotoViewerDecision
    {
        /// <summary>Leave the request alone.</summary>
        None,

        /// <summary>Serve it through the image pipeline (Sec-Fetch-Dest: image).</summary>
        Rewrite,

        /// <summary>Serve it through the image pipeline only if the request carries a valid Jellyfin token.</summary>
        RewriteIfAuthenticated
    }
}
