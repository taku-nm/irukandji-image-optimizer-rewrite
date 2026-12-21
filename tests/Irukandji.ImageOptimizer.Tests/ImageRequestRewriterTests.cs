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
        TvMaxWidth = 3840,
        TvMaxHeight = 2160,
        TvJpegQuality = 85,
        TvWebpQuality = 85,
        EnableClientProfiling = true
    };

    private static Dictionary<string, string> Rewrite(string path, string query, bool webp = false, bool mobile = false, PluginConfiguration cfg = null, ClientProfile? profile = null)
    {
        var q = new QueryCollection(QueryHelpers.ParseQuery(query));
        var p = profile ?? (mobile ? ClientProfile.Mobile : ClientProfile.Desktop);
        var result = ImageRequestRewriter.RewriteQuery(path, q, webp, p, cfg ?? Cfg());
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

    // ---- TV profile ----

    private const string LgWebOs = "Mozilla/5.0 (Web0S; Linux/SmartTV) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.6834.207 Safari/537.36 WebAppManager";

    [Theory]
    [InlineData(LgWebOs, ClientProfile.Tv)]
    [InlineData("Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.5) AppleWebKit/537.36 (KHTML, like Gecko) 85.0.4183.93/6.5 TV Safari/537.36", ClientProfile.Tv)]
    [InlineData("Dalvik/2.1.0 (Linux; U; Android 9; AFTMM Build/PS7624)", ClientProfile.Tv)]                  // Fire TV, says Android
    [InlineData("Mozilla/5.0 (Linux; Android 12; BRAVIA 4K VH2 Build/STT2.230904) AppleWebKit/537.36", ClientProfile.Tv)]
    [InlineData("Jellyfin-AndroidTV/0.18 (Linux; Android 12; Android TV)", ClientProfile.Tv)]
    [InlineData("Mozilla/5.0 (X11; Linux armv7l) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0 Safari/537.36 CrKey/1.56", ClientProfile.Tv)]
    [InlineData("Roku/DVP-14.0 (14.0.4.5227-46)", ClientProfile.Tv)]
    [InlineData("Mozilla/5.0 (Linux; Android 10; HbbTV/1.5.1 (+DRM; Vestel; MB130; 3.0; ; ;)", ClientProfile.Tv)]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 Chrome/131 Mobile Safari/537.36", ClientProfile.Mobile)]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148", ClientProfile.Mobile)]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131 Safari/537.36", ClientProfile.Desktop)]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) Minecraft-CRAFTER/1.0", ClientProfile.Desktop)]          // "AFT" inside a word is not Fire TV
    [InlineData("", ClientProfile.Desktop)]
    public void ProfileDetection(string ua, ClientProfile expected)
    {
        Assert.Equal(expected, ImageRequestRewriter.GetClientProfile(ua, new QueryCollection(), Cfg()));
    }

    [Fact]
    public void ProfilingOff_EveryoneIsDesktop_AndForceParamsWork()
    {
        var off = Cfg();
        off.EnableClientProfiling = false;
        Assert.Equal(ClientProfile.Desktop, ImageRequestRewriter.GetClientProfile(LgWebOs, new QueryCollection(), off));

        var force = new QueryCollection(QueryHelpers.ParseQuery("forceTvProfile=true"));
        Assert.Equal(ClientProfile.Tv, ImageRequestRewriter.GetClientProfile("Mozilla/5.0 (Windows NT 10.0)", force, Cfg()));
    }

    [Fact]
    public void Tv_NoSize_GetsTheFourKBox_AndTvQuality()
    {
        var q = Rewrite("/Items/x/Images/Primary", "quality=96", webp: true, profile: ClientProfile.Tv);
        Assert.Equal("3840", q["maxWidth"]);
        Assert.Equal("2160", q["maxHeight"]);
        Assert.Equal("85", q["quality"]);
    }

    [Theory]
    [InlineData(6000, 4000, 3240, 2160)]   // 3:2 landscape -> limited by height
    [InlineData(4000, 3000, 2880, 2160)]   // 4:3
    [InlineData(2000, 3000, 1440, 2160)]   // portrait
    [InlineData(7680, 3200, 3840, 1600)]   // very wide -> limited by width
    [InlineData(1920, 1080, 1920, 1080)]   // already fits: untouched
    public void Tv_FillSizes_FitInsideTheBox(int w, int h, int ew, int eh)
    {
        var q = Rewrite("/Items/x/Images/Primary", $"fillWidth={w}&fillHeight={h}&quality=80", profile: ClientProfile.Tv);
        if (ew == w && eh == h)
        {
            Assert.Null(q);
            return;
        }

        Assert.Equal(ew.ToString(), q["fillWidth"]);
        Assert.Equal(eh.ToString(), q["fillHeight"]);
    }

    [Fact]
    public void Desktop_IsUnchanged_ByTheBoxLogic()
    {
        var q = Rewrite("/Items/x/Images/Primary", "fillWidth=6000&fillHeight=4000&quality=75");
        Assert.Equal("1920", q["fillWidth"]);
        Assert.Equal("1280", q["fillHeight"]);
    }

    [Theory]
    [InlineData("image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8", true)]   // Chrome / webOS <img>
    [InlineData("image/avif,image/webp,*/*", true)]                                         // Firefox <img>
    [InlineData("image/webp,image/avif,image/jxl,image/heic,image/heic-sequence,video/*;q=0.8,image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5", true)] // Safari
    [InlineData("image/*", true)]
    [InlineData("*/*", false)]                                                               // fetch(), curl, most apps
    [InlineData("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8", false)] // navigation / download
    [InlineData("text/html, image/gif, image/jpeg, *; q=.2, */*; q=.2", false)]           // Java HttpURLConnection default
    [InlineData("application/json, image/png", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ImageAcceptRule(string accept, bool expected)
    {
        Assert.Equal(expected, ImageRequestRewriter.IsImageAccept(accept));
    }
}
