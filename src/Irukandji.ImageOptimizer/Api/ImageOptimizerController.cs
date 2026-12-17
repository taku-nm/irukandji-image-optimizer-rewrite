using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Irukandji.ImageOptimizer.Logging;
using Irukandji.ImageOptimizer.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SkiaSharp;

namespace Irukandji.ImageOptimizer.Api
{
    /// <summary>
    /// Backend for the plugin's settings page. Every endpoint can read, write or delete files on the server,
    /// so the whole controller is restricted to administrators.
    /// </summary>
    [ApiController]
    [Route("ImageOptimizer")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces("application/json")]
    public class ImageOptimizerController : ControllerBase
    {
        private const string TestHttpClientName = "Irukandji.ImageOptimizer.Test";

        private readonly ILibraryManager _libraryManager;
        private readonly IServerApplicationPaths _appPaths;
        private readonly IProviderManager _providerManager;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ImageOptimizerService _optimizer;
        private readonly SweeperService _sweeper;

        public ImageOptimizerController(
            ILibraryManager libraryManager,
            IServerApplicationPaths appPaths,
            IProviderManager providerManager,
            IHttpClientFactory httpClientFactory,
            ImageOptimizerService optimizer)
        {
            _libraryManager = libraryManager;
            _appPaths = appPaths;
            _providerManager = providerManager;
            _httpClientFactory = httpClientFactory;
            _optimizer = optimizer;
            _sweeper = new SweeperService(libraryManager, appPaths, optimizer);
        }

        [HttpGet("Status")]
        public IActionResult GetStatus() => Ok(ImageOptimizerService.GetInitializationStatus());

        [HttpGet("SmartlistsExists")]
        public IActionResult GetSmartlistsExists()
        {
            return Ok(new { Exists = Directory.Exists(Path.Combine(_appPaths.DataPath, "smartlists")) });
        }

        [HttpGet("Libraries")]
        public IActionResult GetLibraries()
        {
            return Ok(_libraryManager.GetVirtualFolders().Select(f => new { f.Name }).ToList());
        }

        [HttpGet("Metadata/Search")]
        public async Task<IActionResult> SearchMetadata([FromQuery] string query, [FromQuery] string imdbId = null)
        {
            if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(imdbId))
            {
                return BadRequest("Search query or IMDb ID must be provided.");
            }

            try
            {
                var searchInfo = new MovieInfo { Name = query ?? string.Empty };
                if (!string.IsNullOrWhiteSpace(imdbId))
                {
                    searchInfo.ProviderIds["Imdb"] = imdbId.Trim();
                }

                var results = await _providerManager
                    .GetRemoteSearchResults<Movie, MovieInfo>(new RemoteSearchQuery<MovieInfo> { SearchInfo = searchInfo }, HttpContext.RequestAborted)
                    .ConfigureAwait(false);

                return Ok(results
                    .Where(r => !string.IsNullOrEmpty(r.ImageUrl))
                    .Select(r => new { r.Name, Year = r.ProductionYear, r.ImageUrl, r.ProviderIds })
                    .ToList());
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Metadata provider search failed", ex);
                return StatusCode(500, "Search failed: " + ex.Message);
            }
        }

        [HttpPost("Metadata/Test")]
        public async Task<IActionResult> TestMetadataOptimization([FromQuery] string imageUrl)
        {
            if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return BadRequest("Image URL must be an absolute http(s) URL.");
            }

            try
            {
                // A dedicated client name: the default Jellyfin client would already optimise the download.
                var client = _httpClientFactory.CreateClient(TestHttpClientName);
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > ImageOptimizerService.MaxInputBytes)
                {
                    return BadRequest("Image is too large.");
                }

                byte[] original = await response.Content.ReadAsByteArrayAsync(HttpContext.RequestAborted).ConfigureAwait(false);
                return BuildTestResponse(original, response.Content.Headers.ContentType?.MediaType);
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Metadata sandbox test failed", ex);
                return StatusCode(500, "Operation failed: " + ex.Message);
            }
        }

        [HttpPost("Test")]
        [RequestSizeLimit(ImageOptimizerService.MaxInputBytes + (1024 * 1024))]
        public async Task<IActionResult> TestOptimization([FromForm] IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest("No test file supplied.");
            }

            if (file.Length > ImageOptimizerService.MaxInputBytes)
            {
                return BadRequest("Image is too large.");
            }

            try
            {
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, HttpContext.RequestAborted).ConfigureAwait(false);
                return BuildTestResponse(ms.ToArray(), file.ContentType);
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Manual sandbox test failed", ex);
                return StatusCode(500, "Operation failed: " + ex.Message);
            }
        }

        private IActionResult BuildTestResponse(byte[] original, string declaredType)
        {
            var config = Plugin.Instance.Configuration;
            string originalType = SniffMime(original) ?? declaredType ?? "application/octet-stream";

            var options = OptimizeOptions.FromConfig(config, config.MaxMetadataDimension, preserveFormat: false);
            var sw = Stopwatch.StartNew();
            var result = _optimizer.Optimize(original, options);
            sw.Stop();

            byte[] optimized = result?.Data ?? original;
            string optimizedType = result?.ContentType ?? originalType;

            int ow = 0, oh = 0, nw = 0, nh = 0;
            double fidelity = 100.0;
            try
            {
                using var a = SKBitmap.Decode(original);
                using var b = SKBitmap.Decode(optimized);
                if (a != null)
                {
                    ow = a.Width;
                    oh = a.Height;
                }

                if (b != null)
                {
                    nw = b.Width;
                    nh = b.Height;
                }

                if (a != null && b != null && result != null)
                {
                    fidelity = ImageOptimizerService.CalculateFidelityScore(a, b);
                }
            }
            catch (Exception)
            {
                // informational only
            }

            if (result != null)
            {
                ow = result.SourceWidth;
                oh = result.SourceHeight;
            }

            return Ok(new
            {
                OriginalSize = original.Length,
                OptimizedSize = optimized.Length,
                OriginalType = originalType,
                OptimizedType = optimizedType,
                OriginalWidth = ow,
                OriginalHeight = oh,
                OptimizedWidth = nw,
                OptimizedHeight = nh,
                OriginalBase64 = "data:" + originalType + ";base64," + Convert.ToBase64String(original),
                OptimizedBase64 = "data:" + optimizedType + ";base64," + Convert.ToBase64String(optimized),
                config.JpegQuality,
                config.JpegProgressive,
                config.WebpQuality,
                config.WebpLossless,
                config.PngCompressionLevel,
                ProcessingTimeMs = sw.ElapsedMilliseconds,
                FidelityScore = fidelity
            });
        }

        private static string SniffMime(byte[] data)
        {
            try
            {
                using var skData = SKData.CreateCopy(data);
                using var codec = SKCodec.Create(skData);
                return codec?.EncodedFormat switch
                {
                    SKEncodedImageFormat.Jpeg => "image/jpeg",
                    SKEncodedImageFormat.Png => "image/png",
                    SKEncodedImageFormat.Webp => "image/webp",
                    SKEncodedImageFormat.Gif => "image/gif",
                    SKEncodedImageFormat.Avif => "image/avif",
                    _ => null
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Checks that the server can create and write files in a backup folder.</summary>
        [HttpPost("Path/Test")]
        public IActionResult TestPathAccess([FromQuery] string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                return BadRequest("Path must be an absolute path.");
            }

            try
            {
                Directory.CreateDirectory(path);
                string testFile = Path.Combine(path, ".irukandji_test_" + Guid.NewGuid().ToString("N") + ".tmp");
                System.IO.File.WriteAllText(testFile, "test");
                System.IO.File.Delete(testFile);
                return Ok(new { Success = true });
            }
            catch (Exception ex)
            {
                return Ok(new { Success = false, ErrorMessage = ex.Message });
            }
        }

        [HttpPost("Sweeper/Run")]
        public IActionResult RunSweeper([FromQuery] bool dryRun, [FromQuery] bool backup, [FromQuery] int startIndex = 0, [FromQuery] string sweepId = null)
        {
            var config = Plugin.Instance.Configuration;
            if (!dryRun && !config.EnableMetadataAvatarTranscoding)
            {
                return BadRequest("Live sweeps are disabled because Metadata/Avatar Transcoding is turned off.");
            }

            try
            {
                var result = _sweeper.RunBatch(dryRun, backup, startIndex, sweepId, HttpContext.RequestAborted);
                return result == null
                    ? Conflict("Another sweep, undo or purge is already running.")
                    : Ok(result);
            }
            catch (OperationCanceledException)
            {
                return StatusCode(499);
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Sweeper batch failed", ex);
                return StatusCode(500, "Sweeper failed: " + ex.Message);
            }
        }

        [HttpPost("Sweeper/Undo")]
        public IActionResult UndoSweep()
        {
            try
            {
                var result = _sweeper.UndoLastSweep();
                return result == null ? Conflict("Another sweep, undo or purge is already running.") : Ok(result);
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Undo failed", ex);
                return StatusCode(500, "Undo failed: " + ex.Message);
            }
        }

        [HttpPost("Sweeper/Purge")]
        public IActionResult PurgeBackups()
        {
            try
            {
                var result = _sweeper.PurgeBackups();
                return result == null ? Conflict("Another sweep, undo or purge is already running.") : Ok(result);
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Purge failed", ex);
                return StatusCode(500, "Purge failed: " + ex.Message);
            }
        }

        [HttpPost("Sweeper/ResetRegistry")]
        public IActionResult ResetRegistry()
        {
            try
            {
                return Ok(_sweeper.ResetRegistry());
            }
            catch (Exception ex)
            {
                PluginLogger.LogError("Registry reset failed", ex);
                return StatusCode(500, "Reset failed: " + ex.Message);
            }
        }
    }
}
