using System;
using Irukandji.ImageOptimizer.Configuration;
using Irukandji.ImageOptimizer.Logging;
using SkiaSharp;

namespace Irukandji.ImageOptimizer.Services
{
    /// <summary>What the caller wants from one optimisation pass.</summary>
    public sealed class OptimizeOptions
    {
        /// <summary>Longest side of the output. 0 keeps the source size.</summary>
        public int MaxDimension { get; set; }

        public int JpegQuality { get; set; } = 75;

        public int WebpQuality { get; set; } = 60;

        public bool WebpLossless { get; set; }

        public int PngCompressionLevel { get; set; } = 6;

        /// <summary>
        /// Keep the container format of the source (JPEG stays JPEG, PNG stays PNG...).
        /// Required whenever the result is written back over a file whose extension must keep matching its content.
        /// </summary>
        public bool PreserveFormat { get; set; }

        /// <summary>Format negotiation only: the consumer can read WebP.</summary>
        public bool AllowWebp { get; set; } = true;

        /// <summary>Format negotiation only: write opaque PNG/GIF sources as JPEG.</summary>
        public bool ConvertOpaqueToJpeg { get; set; } = true;

        /// <summary>Format negotiation only: write transparent sources as WebP (when <see cref="AllowWebp"/>).</summary>
        public bool ConvertTransparentToWebp { get; set; } = true;

        public static OptimizeOptions FromConfig(PluginConfiguration config, int maxDimension, bool preserveFormat)
        {
            return new OptimizeOptions
            {
                MaxDimension = maxDimension,
                JpegQuality = config.JpegQuality,
                WebpQuality = config.WebpQuality,
                WebpLossless = config.WebpLossless,
                PngCompressionLevel = config.PngCompressionLevel,
                PreserveFormat = preserveFormat,
                AllowWebp = true,
                ConvertOpaqueToJpeg = config.ConvertPngToJpg,
                ConvertTransparentToWebp = config.ConvertToWebpForTransparent
            };
        }
    }

    /// <summary>A finished encode.</summary>
    public sealed class OptimizeResult
    {
        public byte[] Data { get; init; }

        public string ContentType { get; init; }

        /// <summary>File extension (with dot) that matches <see cref="ContentType"/>.</summary>
        public string Extension { get; init; }

        public int SourceWidth { get; init; }

        public int SourceHeight { get; init; }

        public int Width { get; init; }

        public int Height { get; init; }
    }

    /// <summary>
    /// Decodes, right-sizes and re-encodes images with the SkiaSharp build that ships inside Jellyfin.
    /// Stateless and thread-safe.
    /// </summary>
    public class ImageOptimizerService
    {
        /// <summary>Refuse inputs above this many bytes (protects the server from huge uploads).</summary>
        public const int MaxInputBytes = 64 * 1024 * 1024;

        /// <summary>Refuse decodes above this many pixels (decompression-bomb guard, ~16K x 12K).</summary>
        public const long MaxSourcePixels = 200_000_000L;

        private static string _initError;
        private static bool _initSuccess;

        public static void SetInitializationError(string error) => _initError = error;

        public static void SetInitializationSuccess() => _initSuccess = true;

        public static object GetInitializationStatus() => new { Success = _initSuccess, ErrorMessage = _initError };

        private static PluginConfiguration GetConfig() => Plugin.Instance?.Configuration ?? new PluginConfiguration();

        /// <summary>Images downloaded by metadata providers, before Jellyfin stores them.</summary>
        public OptimizeResult OptimizeMetadataImage(byte[] input)
        {
            var config = GetConfig();
            if (!config.EnableMetadataAvatarTranscoding)
            {
                return null;
            }

            return Optimize(input, OptimizeOptions.FromConfig(config, config.MaxMetadataDimension, preserveFormat: false));
        }

        /// <summary>User profile pictures uploaded through the API.</summary>
        public OptimizeResult OptimizeAvatarImage(byte[] input)
        {
            var config = GetConfig();
            if (!config.EnableMetadataAvatarTranscoding)
            {
                return null;
            }

            return Optimize(input, OptimizeOptions.FromConfig(config, config.MaxAvatarDimension, preserveFormat: false));
        }

        /// <summary>
        /// Trickplay tile sheets: same format and exact same pixel size, otherwise the tile offsets
        /// Jellyfin stores in its database stop lining up.
        /// </summary>
        public OptimizeResult OptimizeTrickplayImage(byte[] input, Middleware.ClientProfile profile)
        {
            var config = GetConfig();
            var options = OptimizeOptions.FromConfig(config, 0, preserveFormat: true);
            var limits = Middleware.ImageRequestRewriter.GetLimits(profile, config);
            options.JpegQuality = limits.JpegQuality;
            options.WebpQuality = limits.WebpQuality;

            return Optimize(input, options);
        }

        /// <summary>
        /// Core pipeline. Returns null when the input is not something we should touch
        /// (unknown/animated/corrupt/oversized), in which case callers must use the original bytes.
        /// </summary>
        public OptimizeResult Optimize(byte[] input, OptimizeOptions options)
        {
            if (input == null || input.Length == 0 || input.Length > MaxInputBytes || options == null)
            {
                return null;
            }

            try
            {
                using var data = SKData.CreateCopy(input);
                using var codec = SKCodec.Create(data);
                if (codec == null)
                {
                    return null;
                }

                // Animated GIF/WebP would be flattened to their first frame: never touch them.
                if (codec.FrameCount > 1)
                {
                    return null;
                }

                var sourceFormat = codec.EncodedFormat;
                if (sourceFormat != SKEncodedImageFormat.Jpeg
                    && sourceFormat != SKEncodedImageFormat.Png
                    && sourceFormat != SKEncodedImageFormat.Webp
                    && sourceFormat != SKEncodedImageFormat.Gif)
                {
                    return null;
                }

                int srcW = codec.Info.Width;
                int srcH = codec.Info.Height;
                if (srcW <= 0 || srcH <= 0 || (long)srcW * srcH > MaxSourcePixels)
                {
                    return null;
                }

                var origin = codec.EncodedOrigin;
                bool swapsAxes = SwapsAxes(origin);

                // Target size in *display* orientation.
                int displayW = swapsAxes ? srcH : srcW;
                int displayH = swapsAxes ? srcW : srcH;
                var (targetW, targetH) = FitWithin(displayW, displayH, options.MaxDimension);

                // ...and back in *stored* orientation for decoding.
                int decodeW = swapsAxes ? targetH : targetW;
                int decodeH = swapsAxes ? targetW : targetH;

                using var stored = DecodeScaled(codec, decodeW, decodeH);
                if (stored == null)
                {
                    return null;
                }

                using var oriented = ApplyOrigin(stored, origin);
                var bitmap = oriented ?? stored;

                bool transparent = HasTransparency(bitmap);
                var (format, contentType, extension) = ChooseOutputFormat(sourceFormat, transparent, options);
                if (contentType == null)
                {
                    return null;
                }

                using var pixmap = bitmap.PeekPixels();
                if (pixmap == null)
                {
                    return null;
                }

                var encoded = Encode(pixmap, format, options);

                // Format conversion did not pay off (e.g. flat graphics where PNG beats JPEG):
                // fall back to the source format, which still benefits from the resize.
                if (!options.PreserveFormat
                    && format != sourceFormat
                    && (encoded == null || encoded.Size >= input.Length))
                {
                    var (sameFormat, sameType, sameExt) = ChooseOutputFormat(sourceFormat, transparent, new OptimizeOptions { PreserveFormat = true });
                    if (sameType != null)
                    {
                        var fallback = Encode(pixmap, sameFormat, options);
                        if (fallback != null && fallback.Size > 0 && (encoded == null || fallback.Size < encoded.Size))
                        {
                            encoded?.Dispose();
                            encoded = fallback;
                            contentType = sameType;
                            extension = sameExt;
                        }
                        else
                        {
                            fallback?.Dispose();
                        }
                    }
                }

                using var _ = encoded;
                if (encoded == null || encoded.Size == 0)
                {
                    return null;
                }

                return new OptimizeResult
                {
                    Data = encoded.ToArray(),
                    ContentType = contentType,
                    Extension = extension,
                    SourceWidth = displayW,
                    SourceHeight = displayH,
                    Width = bitmap.Width,
                    Height = bitmap.Height
                };
            }
            catch (Exception ex)
            {
                PluginLogger.LogWarning("Image optimisation failed; the original image will be used", ex);
                return null;
            }
        }

        /// <summary>Scale (w, h) down so the longest side is at most <paramref name="maxDim"/>. Never upscales.</summary>
        public static (int Width, int Height) FitWithin(int width, int height, int maxDim)
        {
            if (maxDim <= 0 || (width <= maxDim && height <= maxDim))
            {
                return (width, height);
            }

            if (width >= height)
            {
                int h = (int)Math.Round((double)height * maxDim / width);
                return (maxDim, Math.Max(1, h));
            }

            int w = (int)Math.Round((double)width * maxDim / height);
            return (Math.Max(1, w), maxDim);
        }

        internal static (SKEncodedImageFormat Format, string ContentType, string Extension) ChooseOutputFormat(
            SKEncodedImageFormat source,
            bool transparent,
            OptimizeOptions options)
        {
            if (options.PreserveFormat)
            {
                return source switch
                {
                    SKEncodedImageFormat.Jpeg => (SKEncodedImageFormat.Jpeg, "image/jpeg", ".jpg"),
                    SKEncodedImageFormat.Png => (SKEncodedImageFormat.Png, "image/png", ".png"),
                    SKEncodedImageFormat.Webp => (SKEncodedImageFormat.Webp, "image/webp", ".webp"),
                    // Skia has no GIF encoder.
                    _ => (source, null, null)
                };
            }

            if (transparent)
            {
                if (options.AllowWebp && (options.ConvertTransparentToWebp || source == SKEncodedImageFormat.Webp))
                {
                    return (SKEncodedImageFormat.Webp, "image/webp", ".webp");
                }

                return (SKEncodedImageFormat.Png, "image/png", ".png");
            }

            switch (source)
            {
                case SKEncodedImageFormat.Jpeg:
                    return (SKEncodedImageFormat.Jpeg, "image/jpeg", ".jpg");
                case SKEncodedImageFormat.Webp:
                    return options.AllowWebp
                        ? (SKEncodedImageFormat.Webp, "image/webp", ".webp")
                        : (SKEncodedImageFormat.Jpeg, "image/jpeg", ".jpg");
                default: // opaque PNG or static GIF
                    return options.ConvertOpaqueToJpeg
                        ? (SKEncodedImageFormat.Jpeg, "image/jpeg", ".jpg")
                        : (SKEncodedImageFormat.Png, "image/png", ".png");
            }
        }

        private static SKData Encode(SKPixmap pixmap, SKEncodedImageFormat format, OptimizeOptions options)
        {
            switch (format)
            {
                case SKEncodedImageFormat.Jpeg:
                    return pixmap.Encode(new SKJpegEncoderOptions(
                        Math.Clamp(options.JpegQuality, 1, 100),
                        SKJpegEncoderDownsample.Downsample420,
                        SKJpegEncoderAlphaOption.Ignore));
                case SKEncodedImageFormat.Webp:
                    return pixmap.Encode(new SKWebpEncoderOptions(
                        options.WebpLossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy,
                        Math.Clamp(options.WebpQuality, 1, 100)));
                case SKEncodedImageFormat.Png:
                    return pixmap.Encode(new SKPngEncoderOptions(
                        SKPngEncoderFilterFlags.AllFilters,
                        Math.Clamp(options.PngCompressionLevel, 0, 9)));
                default:
                    return null;
            }
        }

        /// <summary>
        /// Decode straight to the requested size, letting the codec skip work where it can
        /// (libjpeg-turbo DCT scaling), then finish with a high-quality resample.
        /// </summary>
        private static SKBitmap DecodeScaled(SKCodec codec, int targetW, int targetH)
        {
            var srcInfo = codec.Info;
            var alpha = srcInfo.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;

            SKBitmap decoded = null;
            if (targetW < srcInfo.Width || targetH < srcInfo.Height)
            {
                float scale = Math.Max((float)targetW / srcInfo.Width, (float)targetH / srcInfo.Height);
                var scaled = codec.GetScaledDimensions(scale);

                // Only accept codec scaling that does not undershoot the target.
                if (scaled.Width >= targetW && scaled.Height >= targetH)
                {
                    var info = new SKImageInfo(scaled.Width, scaled.Height, SKImageInfo.PlatformColorType, alpha);
                    decoded = new SKBitmap(info);
                    var result = codec.GetPixels(info, decoded.GetPixels());
                    if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                    {
                        decoded.Dispose();
                        decoded = null;
                    }
                }
            }

            if (decoded == null)
            {
                var info = new SKImageInfo(srcInfo.Width, srcInfo.Height, SKImageInfo.PlatformColorType, alpha);
                decoded = new SKBitmap(info);
                var result = codec.GetPixels(info, decoded.GetPixels());
                if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                {
                    decoded.Dispose();
                    return null;
                }
            }

            if (decoded.Width == targetW && decoded.Height == targetH)
            {
                return decoded;
            }

            var finalBitmap = new SKBitmap(new SKImageInfo(targetW, targetH, decoded.ColorType, decoded.AlphaType));
            using (decoded)
            {
                if (!decoded.ScalePixels(finalBitmap, new SKSamplingOptions(SKCubicResampler.Mitchell)))
                {
                    finalBitmap.Dispose();
                    return null;
                }
            }

            return finalBitmap;
        }

        private static bool SwapsAxes(SKEncodedOrigin origin) =>
            origin == SKEncodedOrigin.LeftTop
            || origin == SKEncodedOrigin.RightTop
            || origin == SKEncodedOrigin.RightBottom
            || origin == SKEncodedOrigin.LeftBottom;

        /// <summary>
        /// Bake the EXIF orientation into the pixels. Re-encoding drops EXIF, so without this,
        /// phone photos (avatars especially) would end up sideways.
        /// Returns null when no transform is needed.
        /// </summary>
        private static SKBitmap ApplyOrigin(SKBitmap src, SKEncodedOrigin origin)
        {
            if (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
            {
                return null;
            }

            bool swap = SwapsAxes(origin);
            int w = swap ? src.Height : src.Width;
            int h = swap ? src.Width : src.Height;

            var dst = new SKBitmap(new SKImageInfo(w, h, src.ColorType, src.AlphaType));
            using var canvas = new SKCanvas(dst);
            canvas.Clear(SKColors.Transparent);

            // Each case maps a stored pixel (x, y) to its display position (X, Y).
            switch (origin)
            {
                case SKEncodedOrigin.TopRight: // (2) X = w - x, Y = y
                    canvas.Translate(w, 0);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.BottomRight: // (3) X = w - x, Y = h - y
                    canvas.Translate(w, h);
                    canvas.RotateDegrees(180);
                    break;
                case SKEncodedOrigin.BottomLeft: // (4) X = x, Y = h - y
                    canvas.Translate(0, h);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.LeftTop: // (5) transpose: X = y, Y = x
                    canvas.RotateDegrees(90);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.RightTop: // (6) rotate 90 CW: X = W - y, Y = x
                    canvas.Translate(w, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom: // (7) transverse: X = W - y, Y = H - x
                    canvas.Translate(w, h);
                    canvas.RotateDegrees(90);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.LeftBottom: // (8) rotate 90 CCW: X = y, Y = H - x
                    canvas.Translate(0, h);
                    canvas.RotateDegrees(270);
                    break;
            }

            canvas.DrawBitmap(src, 0, 0);
            canvas.Flush();
            return dst;
        }

        private static bool HasTransparency(SKBitmap bitmap)
        {
            if (bitmap.AlphaType == SKAlphaType.Opaque)
            {
                return false;
            }

            // PlatformColorType is always 4 bytes per pixel with alpha in the last byte (RGBA or BGRA).
            var pixels = bitmap.GetPixelSpan();
            if (bitmap.BytesPerPixel == 4)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] < 255)
                    {
                        return true;
                    }
                }

                return false;
            }

            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    if (bitmap.GetPixel(x, y).Alpha < 255)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// PSNR-based similarity mapped to 1..100 (100 = identical). Both bitmaps are compared
        /// at the smaller one's size in the same colour type.
        /// </summary>
        public static double CalculateFidelityScore(SKBitmap bmp1, SKBitmap bmp2)
        {
            var info = new SKImageInfo(bmp2.Width, bmp2.Height, SKImageInfo.PlatformColorType, SKAlphaType.Premul);
            using var a = new SKBitmap(info);
            using var b = new SKBitmap(info);
            if (!bmp1.ScalePixels(a, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
                || !bmp2.ScalePixels(b, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)))
            {
                return 0.0;
            }

            var span1 = a.GetPixelSpan();
            var span2 = b.GetPixelSpan();
            if (span1.Length == 0 || span1.Length != span2.Length)
            {
                return 0.0;
            }

            double sumSquaredError = 0;
            for (int i = 0; i < span1.Length; i++)
            {
                int diff = span1[i] - span2[i];
                sumSquaredError += diff * diff;
            }

            double mse = sumSquaredError / span1.Length;
            if (mse == 0)
            {
                return 100.0;
            }

            double psnr = 10.0 * Math.Log10((255.0 * 255.0) / mse);
            double score = (psnr - 20.0) / (50.0 - 20.0) * 100.0;
            return Math.Round(Math.Clamp(score, 1.0, 100.0), 1);
        }
    }
}
