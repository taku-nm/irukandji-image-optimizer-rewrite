using Irukandji.ImageOptimizer.Services;
using SkiaSharp;
using Xunit;

namespace Irukandji.ImageOptimizer.Tests;

public class ImageOptimizerServiceTests
{
    private readonly ImageOptimizerService _svc = new();

    private static OptimizeOptions Opts(int maxDim = 0, bool preserve = false) => new()
    {
        MaxDimension = maxDim,
        JpegQuality = 75,
        WebpQuality = 60,
        PreserveFormat = preserve,
        AllowWebp = true,
        ConvertOpaqueToJpeg = true,
        ConvertTransparentToWebp = true
    };

    private static SKEncodedImageFormat FormatOf(byte[] data)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        return codec.EncodedFormat;
    }

    [Theory]
    [InlineData(4000, 2000, 1920, 1920, 960)]
    [InlineData(2000, 4000, 1920, 960, 1920)]
    [InlineData(800, 600, 1920, 800, 600)]
    [InlineData(800, 600, 0, 800, 600)]
    [InlineData(1001, 1, 100, 100, 1)]
    public void FitWithin_ScalesLongestSideAndNeverUpscales(int w, int h, int max, int ew, int eh)
    {
        Assert.Equal((ew, eh), ImageOptimizerService.FitWithin(w, h, max));
    }

    [Fact]
    public void OpaquePng_BecomesJpeg_AndIsResized()
    {
        using var bmp = TestImages.NoisyBitmap(1200, 800);
        var png = TestImages.Encode(bmp, SKEncodedImageFormat.Png);

        var r = _svc.Optimize(png, Opts(maxDim: 600));

        Assert.NotNull(r);
        Assert.Equal("image/jpeg", r.ContentType);
        Assert.Equal(".jpg", r.Extension);
        Assert.Equal(SKEncodedImageFormat.Jpeg, FormatOf(r.Data));
        Assert.Equal((600, 400), (r.Width, r.Height));
        Assert.Equal((1200, 800), (r.SourceWidth, r.SourceHeight));
        Assert.True(r.Data.Length < png.Length);
    }

    [Fact]
    public void TransparentPng_BecomesWebp_AndKeepsAlpha()
    {
        using var bmp = TestImages.QuadrantBitmap(200, 200, transparentCorner: true);
        var png = TestImages.Encode(bmp, SKEncodedImageFormat.Png);

        var r = _svc.Optimize(png, Opts());

        Assert.NotNull(r);
        Assert.Equal("image/webp", r.ContentType);
        using var decoded = SKBitmap.Decode(r.Data);
        Assert.True(decoded.GetPixel(150, 150).Alpha < 10);
        Assert.Equal(255, decoded.GetPixel(50, 50).Alpha);
    }

    [Fact]
    public void TransparentPng_StaysPng_WhenWebpNotAllowed()
    {
        using var bmp = TestImages.QuadrantBitmap(64, 64, transparentCorner: true);
        var o = Opts();
        o.AllowWebp = false;

        var r = _svc.Optimize(TestImages.Encode(bmp, SKEncodedImageFormat.Png), o);

        Assert.Equal("image/png", r.ContentType);
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public void PreserveFormat_NeverChangesContainer(SKEncodedImageFormat format, string mime)
    {
        using var bmp = TestImages.NoisyBitmap(300, 200);
        var input = TestImages.Encode(bmp, format, 100);

        var r = _svc.Optimize(input, Opts(maxDim: 150, preserve: true));

        Assert.NotNull(r);
        Assert.Equal(mime, r.ContentType);
        Assert.Equal(format, FormatOf(r.Data));
        Assert.Equal((150, 100), (r.Width, r.Height));
    }

    [Fact]
    public void PreserveFormat_WithoutMaxDimension_KeepsExactSize()
    {
        // Trickplay sheets: Jellyfin stores tile geometry, so the pixel size must not move.
        using var bmp = TestImages.NoisyBitmap(1600, 900);
        var jpg = TestImages.Encode(bmp, SKEncodedImageFormat.Jpeg, 98);

        var r = _svc.Optimize(jpg, Opts(maxDim: 0, preserve: true));

        Assert.Equal((1600, 900), (r.Width, r.Height));
        Assert.True(r.Data.Length < jpg.Length);
    }

    [Fact]
    public void FlatGraphicPng_StaysPng_WhenJpegWouldBeLarger()
    {
        // 1px checkerboard: tiny as PNG, huge as JPEG.
        using var bmp = new SKBitmap(new SKImageInfo(2000, 1000, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (int y = 0; y < 1000; y++)
            for (int x = 0; x < 2000; x++)
                bmp.SetPixel(x, y, ((x + y) & 1) == 0 ? SKColors.Black : SKColors.White);
        var png = TestImages.Encode(bmp, SKEncodedImageFormat.Png);

        // No resize, so the pattern survives and JPEG loses badly.
        var r = _svc.Optimize(png, Opts(maxDim: 0));

        Assert.NotNull(r);
        Assert.Equal("image/png", r.ContentType);
        Assert.Equal((2000, 1000), (r.Width, r.Height));
    }

    [Fact]
    public void AnimatedGif_IsLeftAlone()
    {
        var gif = TestImages.AnimatedGif();
        using (var codec = SKCodec.Create(new SKMemoryStream(gif)))
        {
            Assert.NotNull(codec);
            Assert.Equal(2, codec.FrameCount);
        }

        Assert.Null(_svc.Optimize(gif, Opts()));
        Assert.Null(_svc.Optimize(gif, Opts(preserve: true)));
    }

    [Fact]
    public void GarbageInput_ReturnsNull()
    {
        Assert.Null(_svc.Optimize(new byte[] { 1, 2, 3, 4, 5 }, Opts()));
        Assert.Null(_svc.Optimize(Array.Empty<byte>(), Opts()));
        Assert.Null(_svc.Optimize(null, Opts()));
    }

    // EXIF orientation -> where each stored quadrant must land on screen (TL, TR, BL, BR of the displayed image).
    // Stored quadrants are TL=0, TR=1, BL=2, BR=3.
    [Theory]
    [InlineData(1, new[] { 0, 1, 2, 3 })]
    [InlineData(2, new[] { 1, 0, 3, 2 })]
    [InlineData(3, new[] { 3, 2, 1, 0 })]
    [InlineData(4, new[] { 2, 3, 0, 1 })]
    [InlineData(5, new[] { 0, 2, 1, 3 })]
    [InlineData(6, new[] { 2, 0, 3, 1 })]
    [InlineData(7, new[] { 3, 1, 2, 0 })]
    [InlineData(8, new[] { 1, 3, 0, 2 })]
    public void ExifOrientation_IsBakedIntoPixels(int orientation, int[] expectedQuadrants)
    {
        using var bmp = TestImages.QuadrantBitmap(80, 40);
        var jpeg = TestImages.WithExifOrientation(TestImages.Encode(bmp, SKEncodedImageFormat.Jpeg, 100), orientation);

        var r = _svc.Optimize(jpeg, Opts(preserve: true));

        Assert.NotNull(r);
        bool swapped = orientation >= 5;
        Assert.Equal(swapped ? (40, 80) : (80, 40), (r.Width, r.Height));

        using var outBmp = SKBitmap.Decode(r.Data);
        int w = outBmp.Width, h = outBmp.Height;
        var samples = new[]
        {
            outBmp.GetPixel(w / 4, h / 4), outBmp.GetPixel(3 * w / 4, h / 4),
            outBmp.GetPixel(w / 4, 3 * h / 4), outBmp.GetPixel(3 * w / 4, 3 * h / 4)
        };

        for (int i = 0; i < 4; i++)
        {
            var expected = TestImages.Quadrants[expectedQuadrants[i]];
            var actual = samples[i];
            Assert.True(
                Math.Abs(expected.Red - actual.Red) < 40 && Math.Abs(expected.Green - actual.Green) < 40 && Math.Abs(expected.Blue - actual.Blue) < 40,
                $"orientation {orientation}, display quadrant {i}: expected {expected}, got {actual}");
        }
    }

    [Fact]
    public void FidelityScore_IdenticalIs100_AndDegradesWithQuality()
    {
        using var bmp = TestImages.NoisyBitmap(200, 200);
        using var same = bmp.Copy();
        Assert.Equal(100.0, ImageOptimizerService.CalculateFidelityScore(bmp, same));

        using var lossy = SKBitmap.Decode(TestImages.Encode(bmp, SKEncodedImageFormat.Jpeg, 10));
        double score = ImageOptimizerService.CalculateFidelityScore(bmp, lossy);
        Assert.InRange(score, 1.0, 99.9);
    }
}
