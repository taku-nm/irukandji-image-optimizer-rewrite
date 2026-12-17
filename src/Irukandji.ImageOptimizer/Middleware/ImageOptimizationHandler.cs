using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Irukandji.ImageOptimizer.Logging;
using Irukandji.ImageOptimizer.Services;

namespace Irukandji.ImageOptimizer.Middleware
{
    /// <summary>
    /// Attached to Jellyfin's default named HttpClient, which ProviderManager uses to download remote artwork.
    /// Recompresses image responses before Jellyfin saves them. Jellyfin picks the saved file's extension from
    /// the response Content-Type, so the new Content-Type always matches the new bytes.
    /// </summary>
    public class ImageOptimizationHandler : DelegatingHandler
    {
        private readonly ImageOptimizerService _optimizer;

        public ImageOptimizationHandler(ImageOptimizerService optimizer)
        {
            _optimizer = optimizer;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

            var config = Plugin.Instance?.Configuration;
            if (config == null
                || !config.EnableMetadataAvatarTranscoding
                || request.Method != HttpMethod.Get
                || !response.IsSuccessStatusCode
                || response.Content == null)
            {
                return response;
            }

            // Only well-labelled images: an unlabelled body gets its extension from the URL in Jellyfin,
            // which we could not keep consistent if we changed the format.
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.IsNullOrEmpty(mediaType)
                || !(mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase)
                     || mediaType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase)
                     || mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase)
                     || mediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase)))
            {
                return response;
            }

            if (response.Content.Headers.ContentLength is long len && len > ImageOptimizerService.MaxInputBytes)
            {
                return response;
            }

            try
            {
                byte[] original = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var result = _optimizer.OptimizeMetadataImage(original);

                var oldContent = response.Content;
                HttpContent newContent;
                if (result != null && result.Data.Length < original.Length)
                {
                    newContent = new ByteArrayContent(result.Data);
                    newContent.Headers.ContentType = new MediaTypeHeaderValue(result.ContentType);
                    PluginLogger.LogDebug($"Metadata image {request.RequestUri} optimised: {original.Length} -> {result.Data.Length} bytes ({result.ContentType})");
                }
                else
                {
                    // Already read: hand back a fresh buffered copy of the original.
                    newContent = new ByteArrayContent(original);
                    newContent.Headers.ContentType = oldContent.Headers.ContentType;
                }

                foreach (var header in oldContent.Headers)
                {
                    if (!header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                        && !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        && !header.Key.Equals("Content-MD5", StringComparison.OrdinalIgnoreCase)
                        && !header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        newContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                response.Content = newContent;
                oldContent.Dispose();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                PluginLogger.LogWarning("Metadata image download hook failed; Jellyfin will retry with the original", ex);
            }

            return response;
        }
    }
}
