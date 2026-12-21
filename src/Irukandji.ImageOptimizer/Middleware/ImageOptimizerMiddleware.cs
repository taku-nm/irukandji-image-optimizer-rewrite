using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Irukandji.ImageOptimizer.Configuration;
using Irukandji.ImageOptimizer.Logging;
using Irukandji.ImageOptimizer.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Irukandji.ImageOptimizer.Middleware
{
    /// <summary>
    /// Sits in front of Jellyfin's pipeline and does three things:
    /// 1. rewrites image GET queries (quality / size caps) so Jellyfin's own image engine produces smaller files;
    /// 2. optionally recompresses trickplay tiles *after* Jellyfin has authorised and served them;
    /// 3. shrinks user/item image uploads before Jellyfin stores them.
    /// Every branch fails open: on any error the request continues untouched.
    /// </summary>
    public class ImageOptimizerMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ImageOptimizerService _optimizer;
        private readonly ILibraryManager _libraryManager;
        private readonly IAuthorizationContext _authorizationContext;

        public ImageOptimizerMiddleware(
            RequestDelegate next,
            ImageOptimizerService optimizer,
            ILibraryManager libraryManager,
            IAuthorizationContext authorizationContext)
        {
            _next = next;
            _optimizer = optimizer;
            _libraryManager = libraryManager;
            _authorizationContext = authorizationContext;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var request = context.Request;
            var path = request.Path.Value ?? string.Empty;
            var method = request.Method;
            var config = Plugin.Instance?.Configuration;

            if (config == null)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (config.EnableOnTheFlyTranscoding && config.OptimizePhotoViewer && HttpMethods.IsGet(method)
                && path.EndsWith("/Download", StringComparison.OrdinalIgnoreCase))
            {
                await TryRewritePhotoViewerDownloadAsync(context, path, config).ConfigureAwait(false);
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (config.EnableOnTheFlyTranscoding && ImageRequestRewriter.IsImageGet(method, path))
            {
                TryRewriteImageQuery(context, path, config);
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (config.EnableOnTheFlyTranscoding && config.EnableTrickplayRecompression && ImageRequestRewriter.IsTrickplayTile(method, path))
            {
                await ServeTrickplayAsync(context, path, config).ConfigureAwait(false);
                return;
            }

            if (config.EnableMetadataAvatarTranscoding && ImageRequestRewriter.IsImageUpload(method, path))
            {
                try
                {
                    await RewriteUploadAsync(context, path).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    PluginLogger.LogWarning("Could not optimise uploaded image; storing the original", ex);
                    if (request.Body.CanSeek)
                    {
                        request.Body.Position = 0;
                    }
                }
            }

            await _next(context).ConfigureAwait(false);
        }

        private static void TryRewriteImageQuery(HttpContext context, string path, PluginConfiguration config)
        {
            try
            {
                var request = context.Request;
                var profile = ImageRequestRewriter.GetClientProfile(request, config);
                var rewritten = ImageRequestRewriter.RewriteQuery(path, request.Query, ImageRequestRewriter.AcceptsWebp(request), profile, config);
                if (rewritten.HasValue)
                {
                    request.QueryString = rewritten.Value;
                }

                if (config.EnableClientProfiling)
                {
                    // Output now depends on the User-Agent: tell shared caches / reverse proxies.
                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.UserAgent);
                        return Task.CompletedTask;
                    });
                }
            }
            catch (Exception ex)
            {
                PluginLogger.LogWarning("Image query rewrite failed; passing the request through unchanged", ex);
            }
        }

        /// <summary>
        /// Photo viewer: a browser loading <c>/Items/{id}/Download</c> as an image gets the photo through Jellyfin's image
        /// engine instead of the original file. Image loads are recognised by <c>Sec-Fetch-Dest: image</c>, or, when the
        /// browser sends no <c>Sec-Fetch-*</c> headers (plain HTTP), by an image <c>Accept</c> header plus a valid token.
        /// Anything else passes through untouched.
        /// </summary>
        private async Task TryRewritePhotoViewerDownloadAsync(HttpContext context, string path, PluginConfiguration config)
        {
            try
            {
                var request = context.Request;
                var profile = ImageRequestRewriter.GetClientProfile(request, config);
                var decision = ImageRequestRewriter.DecidePhotoViewerDownload(
                    request.Method,
                    path,
                    request.Headers,
                    request.Query,
                    id => _libraryManager?.GetItemById(id) is Photo,
                    ImageRequestRewriter.AcceptsWebp(request),
                    profile,
                    config,
                    out var newPath,
                    out var newQuery);

                if (decision == PhotoViewerDecision.None)
                {
                    return;
                }

                if (decision == PhotoViewerDecision.RewriteIfAuthenticated)
                {
                    // Same token rules as Jellyfin itself (ApiKey, and api_key / X-Emby-Token when legacy authorization
                    // is enabled). This overload does not cache its result on the request, so Jellyfin's own
                    // authentication later runs exactly as before.
                    var auth = _authorizationContext == null
                        ? null
                        : await _authorizationContext.GetAuthorizationInfo(request).ConfigureAwait(false);
                    if (auth == null || !auth.IsAuthenticated)
                    {
                        return;
                    }
                }

                request.Path = newPath;
                request.QueryString = newQuery;

                context.Response.OnStarting(() =>
                {
                    // The same URL returns the original file for a real download: caches must keep them apart.
                    context.Response.Headers.Append(HeaderNames.Vary, "Sec-Fetch-Dest");
                    if (config.EnableClientProfiling)
                    {
                        context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.UserAgent);
                    }

                    return Task.CompletedTask;
                });

                PluginLogger.LogDebug($"Photo viewer download {path} served through the image pipeline ({profile}, {decision})");
            }
            catch (Exception ex)
            {
                PluginLogger.LogWarning("Photo viewer rewrite failed; passing the download through unchanged", ex);
            }
        }

        /// <summary>
        /// Let Jellyfin run normally (authentication included), capture the tile, recompress it once,
        /// and serve the smaller version. Range/conditional responses pass straight through.
        /// </summary>
        private async Task ServeTrickplayAsync(HttpContext context, string path, PluginConfiguration config)
        {
            if (context.Request.Headers.ContainsKey(HeaderNames.Range))
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var profile = ImageRequestRewriter.GetClientProfile(context.Request, config);
            // Swap the body feature (not just Response.Body) so nothing downstream can start the real response.
            var originalFeature = context.Features.Get<IHttpResponseBodyFeature>();
            using var buffer = new MemoryStream();
            var bufferFeature = new StreamResponseBodyFeature(buffer);
            context.Features.Set<IHttpResponseBodyFeature>(bufferFeature);

            try
            {
                await _next(context).ConfigureAwait(false);
                await bufferFeature.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                context.Features.Set(originalFeature);
            }

            var response = context.Response;
            byte[] payload = buffer.ToArray();

            if (response.StatusCode == StatusCodes.Status200OK
                && (response.ContentType ?? string.Empty).StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                && payload.Length > 0)
            {
                try
                {
                    string validator = response.Headers.LastModified.ToString() + "|" + payload.Length;
                    string key = path.ToLowerInvariant() + "|p=" + profile;

                    if (!TrickplayCache.TryGet(key, validator, out var entry))
                    {
                        var result = _optimizer.OptimizeTrickplayImage(payload, profile);
                        entry = new TrickplayCache.Entry
                        {
                            Data = result != null && result.Data.Length < payload.Length ? result.Data : null,
                            ContentType = result?.ContentType,
                            SourceValidator = validator
                        };
                        TrickplayCache.Set(key, entry);
                    }

                    if (entry.Data != null)
                    {
                        payload = entry.Data;
                        response.ContentType = entry.ContentType;
                        response.Headers.Remove(HeaderNames.ETag);
                        response.Headers.Remove(HeaderNames.AcceptRanges);
                        response.Headers.Append(HeaderNames.Vary, HeaderNames.UserAgent);
                    }
                }
                catch (Exception ex)
                {
                    PluginLogger.LogWarning("Trickplay recompression failed; serving the original tile", ex);
                }
            }

            if (!response.HasStarted)
            {
                response.ContentLength = payload.Length;
            }

            if (!HttpMethods.IsHead(context.Request.Method) && payload.Length > 0)
            {
                await originalFeature.Stream.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Jellyfin's image upload endpoints take a base64 body whose Content-Type names the image format
        /// (the stored file's extension comes from it). Decode, optimise, re-encode, and fix the headers.
        /// </summary>
        private async Task RewriteUploadAsync(HttpContext context, string path)
        {
            var request = context.Request;
            long maxEncodedBytes = (ImageOptimizerService.MaxInputBytes / 3L * 4L) + 1024;
            if (request.ContentLength is long declared && declared > maxEncodedBytes)
            {
                return;
            }

            request.EnableBuffering();
            string body;
            using (var reader = new StreamReader(request.Body, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 81920, leaveOpen: true))
            {
                body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            }

            request.Body.Position = 0;
            if (body.Length == 0 || body.Length > maxEncodedBytes)
            {
                return;
            }

            byte[] imageBytes;
            try
            {
                imageBytes = Convert.FromBase64String(body.Trim());
            }
            catch (FormatException)
            {
                // Not base64: leave it to Jellyfin to reject or accept as it sees fit.
                return;
            }

            var result = ImageRequestRewriter.IsUserImageUpload(path)
                ? _optimizer.OptimizeAvatarImage(imageBytes)
                : _optimizer.OptimizeMetadataImage(imageBytes);

            if (result == null || result.Data.Length >= imageBytes.Length)
            {
                return;
            }

            var newBody = Encoding.ASCII.GetBytes(Convert.ToBase64String(result.Data));
            request.Body = new MemoryStream(newBody, writable: false);
            request.ContentLength = newBody.Length;
            request.ContentType = result.ContentType;
            PluginLogger.LogDebug($"Upload to {path} optimised: {imageBytes.Length} -> {result.Data.Length} bytes ({result.ContentType})");
        }
    }
}
