using Irukandji.ImageOptimizer.Configuration;
using Irukandji.ImageOptimizer.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace Irukandji.ImageOptimizer.Tests;

public class ImageRequestRewriterTests
{
    private static PluginConfiguration Cfg() => new()
    {
        JpegQuality = 75,
        WebpQuality = 60,
        MobileJpegQuality = 50,
        MobileWebpQuality = 45,
        MaxClientDimension = 1920,
        MobileMaxDimension = 720,
        EnableClientProfiling = true
    };

    private static Dictionary<string, string> Rewrite(string path, string query, bool webp = false, bool mobile = false, PluginConfiguration cfg = null)
    {
        var q = new QueryCollection(QueryHelpers.ParseQuery(query));
        var result = ImageRequestRewriter.RewriteQuery(path, q, webp, mobile, cfg ?? Cfg());
        if (result == null)
        {
            return null;
        }

        return QueryHelpers.ParseQuery(result.Value.Value).ToDictionary(k => k.Key, k => k.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("GET", "/Items/0123/Images/Primary", true)]
    [InlineData("HEAD", "/Items/0123/Images/Backdrop/2", true)]
    [InlineData("GET", "/jellyfin/Items/0123/Images/Primary", true)]
    [InlineData("GET", "/Persons/John%20Doe/Images/Primary", true)]
    [InlineData("GET", "/Users/abc/Images/Primary", true)]
    [InlineData("GET", "/UserImage", true)]
    [InlineData("GET", "/Items/0123/Images", false)]          // JSON list of images
    [InlineData("POST", "/Items/0123/Images/Primary", false)]
    [InlineData("GET", "/Items/0123/PlaybackInfo", false)]
    [InlineData("GET", "/web/assets/img/banner-light.png", false)]
    public void IsImageGet(string method, string path, bool expected)
    {
        Assert.Equal(expected, ImageRequestRewriter.IsImageGet(method, path));
    }

    [Theory]
    [InlineData("GET", "/Videos/abc/Trickplay/320/0.jpg", true)]
    [InlineData("GET", "/Videos/abc/Trickplay/320/tiles.m3u8", false)]
    [InlineData("POST", "/Videos/abc/Trickplay/320/0.jpg", false)]
    public void IsTrickplayTile(string method, string path, bool expected)
    {
        Assert.Equal(expected, ImageRequestRewriter.IsTrickplayTile(method, path));
    }

    [Theory]
    [InlineData("/UserImage", true)]
    [InlineData("/Users/abc/Images/Primary", true)]
    [InlineData("/Items/abc/Images/Primary", true)]
    [InlineData("/Items/abc/Images/Primary/0/Index", false)]
    public void IsImageUpload(string path, bool expected)
    {
        Assert.Equal(expected, ImageRequestRewriter.IsImageUpload("POST", path));
    }

    [Fact]
    public void WebClientQuality96_IsLoweredToConfiguredJpegQuality()
    {
        var q = Rewrite("/Items/x/Images/Primary", "fillHeight=446&fillWidth=297&quality=96&tag=abc");
        Assert.Equal("75", q["quality"]);
        Assert.Equal("446", q["fillHeight"]);
        Assert.Equal("297", q["fillWidth"]);
        Assert.Equal("abc", q["tag"]);
    }

    [Fact]
    public void WebpClients_GetWebpQuality()
    {
        Assert.Equal("60", Rewrite("/Items/x/Images/Primary", "quality=96&maxWidth=300", webp: true)["quality"]);
    }

    [Fact]
    public void LowerRequestedQuality_IsKept()
    {
        Assert.Null(Rewrite("/Items/x/Images/Primary", "quality=40&maxWidth=300"));
    }

    [Fact]
    public void MissingQuality_IsAdded_BecauseJellyfinDefaultsTo100()
    {
        Assert.Equal("75", Rewrite("/Items/x/Images/Primary", "maxWidth=300")["quality"]);
    }

    [Fact]
    public void ExplicitPng_QualityIsLeftAlone()
    {
        Assert.Null(Rewrite("/Items/x/Images/Logo", "format=png&maxWidth=300"));
    }

    [Fact]
    public void NoSizeParams_GetDesktopCap()
    {
        var q = Rewrite("/Items/x/Images/Backdrop", "tag=t");
        Assert.Equal("1920", q["maxWidth"]);
        Assert.Equal("1920", q["maxHeight"]);
    }

    [Fact]
    public void OversizedFill_IsScaledProportionally()
    {
        var q = Rewrite("/Items/x/Images/Primary", "fillWidth=2000&fillHeight=3000&quality=50", mobile: true);
        Assert.Equal("480", q["fillWidth"]);
        Assert.Equal("720", q["fillHeight"]);
        Assert.Equal("50", q["quality"]);
    }

    [Fact]
    public void LegacySizedRoute_OnlyQualityChanges()
    {
        var q = Rewrite("/Items/x/Images/Primary/0/tag/Jpg/4000/4000/0/0", "quality=90");
        Assert.Equal("75", q["quality"]);
        Assert.False(q.ContainsKey("maxWidth"));
    }

    [Fact]
    public void Bypass_DoesNothing()
    {
        Assert.Null(Rewrite("/Items/x/Images/Primary", "bypassOptimizer=true&quality=100"));
    }

    [Fact]
    public void ZeroCap_DisablesSizing()
    {
        var cfg = Cfg();
        cfg.MaxClientDimension = 0;
        var q = Rewrite("/Items/x/Images/Primary", "maxWidth=5000&quality=75", cfg: cfg);
        Assert.Null(q);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148", true)]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 Chrome/120 Mobile Safari/537.36", true)]
    [InlineData("Dalvik/2.1.0 (Linux; U; Android 12; AFTKA Build/PS7633)", false)]       // Fire TV
    [InlineData("Mozilla/5.0 (Linux; Android 11; BRAVIA 4K VH2 Build/RTM1)", false)]
    [InlineData("Jellyfin-AndroidTV/0.18 (Linux; Android 12; Android TV)", false)]
    [InlineData("Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.5) AppleWebKit/537.36", false)]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120 Safari/537.36", false)]
    [InlineData("", false)]
    public void MobileDetection(string ua, bool expected)
    {
        Assert.Equal(expected, ImageRequestRewriter.IsMobileUserAgent(ua));
    }
}
