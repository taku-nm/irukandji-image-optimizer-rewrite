using Irukandji.ImageOptimizer.Configuration;
using Irukandji.ImageOptimizer.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace Irukandji.ImageOptimizer.Tests;

public class PhotoViewerRewriteTests
{
    private const string Id = "a741bc058d7d471f58a6c3fd7ce01b6c"; // Jellyfin's 32-hex "N" form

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
        EnableOnTheFlyTranscoding = true,
        OptimizePhotoViewer = true
    };

    private const string ImgAccept = "image/avif,image/webp,image/apng,image/svg+xml,image/*,*/*;q=0.8";

    private sealed class Result
    {
        public PhotoViewerDecision Decision;
        public bool Rewritten => Decision == PhotoViewerDecision.Rewrite;
        public string Path;
        public Dictionary<string, string> Query;
        public int IsPhotoCalls;
    }

    private static Result Run(
        string path = "/Items/" + Id + "/Download",
        string method = "GET",
        string secFetchDest = "image",
        string query = "api_key=secret123",
        bool photo = true,
        bool webp = true,
        bool mobile = false,
        PluginConfiguration cfg = null,
        string accept = ImgAccept,
        ClientProfile? profile = null)
    {
        var headers = new HeaderDictionary();
        if (secFetchDest != null)
        {
            headers["Sec-Fetch-Dest"] = secFetchDest;
        }

        if (accept != null)
        {
            headers["Accept"] = accept;
        }

        var r = new Result();
        r.Decision = ImageRequestRewriter.DecidePhotoViewerDownload(
            method,
            path,
            headers,
            new QueryCollection(QueryHelpers.ParseQuery(query)),
            _ => { r.IsPhotoCalls++; return photo; },
            webp,
            profile ?? (mobile ? ClientProfile.Mobile : ClientProfile.Desktop),
            cfg ?? Cfg(),
            out var newPath,
            out var newQuery);
        r.Path = newPath;
        r.Query = QueryHelpers.ParseQuery(newQuery.Value).ToDictionary(k => k.Key, k => k.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        return r;
    }

    [Fact]
    public void ViewerImageLoad_OfPhoto_GoesToPrimaryImage_WithDesktopCaps_AndWithoutApiKey()
    {
        var r = Run();
        Assert.True(r.Rewritten);
        Assert.Equal("/Items/" + Id + "/Images/Primary", r.Path);
        Assert.Equal("1920", r.Query["maxWidth"]);
        Assert.Equal("1920", r.Query["maxHeight"]);
        Assert.Equal("60", r.Query["quality"]);
        Assert.False(r.Query.ContainsKey("api_key"));
    }

    [Fact]
    public void NonWebpBrowser_GetsJpegQuality()
    {
        Assert.Equal("75", Run(webp: false).Query["quality"]);
    }

    [Fact]
    public void BaseUrlPrefix_IsKept()
    {
        var r = Run(path: "/jellyfin/Items/" + Id + "/Download");
        Assert.True(r.Rewritten);
        Assert.Equal("/jellyfin/Items/" + Id + "/Images/Primary", r.Path);
    }

    [Fact]
    public void DashedGuid_IsAccepted_CaseInsensitivePath()
    {
        var r = Run(path: "/items/a741bc05-8d7d-471f-58a6-c3fd7ce01b6c/download");
        Assert.True(r.Rewritten);
        Assert.Equal("/Items/a741bc05-8d7d-471f-58a6-c3fd7ce01b6c/Images/Primary", r.Path);
    }

    [Fact]
    public void MobileClient_GetsMobileCaps()
    {
        var r = Run(mobile: true);
        Assert.Equal("720", r.Query["maxWidth"]);
        Assert.Equal("720", r.Query["maxHeight"]);
        Assert.Equal("45", r.Query["quality"]);
        Assert.Equal("50", Run(mobile: true, webp: false).Query["quality"]);
    }

    [Theory]
    [InlineData("document")]
    [InlineData("empty")]
    [InlineData("iframe")]
    public void SecFetchDestOtherThanImage_IsUntouched_EvenWithImageAccept(string dest)
    {
        var r = Run(secFetchDest: dest);
        Assert.Equal(PhotoViewerDecision.None, r.Decision);
        Assert.Null(r.Path);
    }

    // ---- No Sec-Fetch-* (plain-HTTP origins such as the LG webOS app) ----

    [Fact]
    public void NoSecFetch_ImageAccept_NeedsAValidToken()
    {
        var r = Run(secFetchDest: null);
        Assert.Equal(PhotoViewerDecision.RewriteIfAuthenticated, r.Decision);
        Assert.Equal("/Items/" + Id + "/Images/Primary", r.Path);
        Assert.False(r.Query.ContainsKey("api_key"));
    }

    [Theory]
    [InlineData("*/*")]                                                                         // fetch() default: the zoom add-on, curl, apps
    [InlineData("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8")] // download / navigation
    [InlineData("text/html, image/gif, image/jpeg, *; q=.2, */*; q=.2")]                      // Java default
    [InlineData(null)]                                                                          // OkHttp (Android app downloads)
    public void NoSecFetch_NonImageAccept_IsUntouched(string accept)
    {
        var r = Run(secFetchDest: null, accept: accept);
        Assert.Equal(PhotoViewerDecision.None, r.Decision);
        Assert.Equal(0, r.IsPhotoCalls);
    }

    [Fact]
    public void NoSecFetch_NonPhoto_IsUntouched()
    {
        Assert.Equal(PhotoViewerDecision.None, Run(secFetchDest: null, photo: false).Decision);
    }

    // ---- TV profile in the viewer ----

    [Fact]
    public void Tv_GetsTheFourKBox_AndTvQuality()
    {
        var r = Run(secFetchDest: null, profile: ClientProfile.Tv);
        Assert.Equal("3840", r.Query["maxWidth"]);
        Assert.Equal("2160", r.Query["maxHeight"]);
        Assert.Equal("85", r.Query["quality"]);
        Assert.False(r.Query.ContainsKey("format"));
    }

    [Fact]
    public void Tv_PreferJpeg_AsksForJpegAtJpegQuality()
    {
        var cfg = Cfg();
        cfg.TvPreferJpeg = true;
        cfg.TvJpegQuality = 88;
        var r = Run(profile: ClientProfile.Tv, cfg: cfg);
        Assert.Equal("jpg", r.Query["format"]);
        Assert.Equal("88", r.Query["quality"]);

        // ...and only for TVs.
        Assert.False(Run(cfg: cfg).Query.ContainsKey("format"));
    }

    [Fact]
    public void HeaderValue_IsCaseInsensitive()
    {
        Assert.True(Run(secFetchDest: "Image").Rewritten);
    }

    [Fact]
    public void NonPhotoItems_AreUntouched()
    {
        var r = Run(photo: false);
        Assert.False(r.Rewritten);
        Assert.Equal(1, r.IsPhotoCalls);
    }

    [Fact]
    public void NonGuidId_IsUntouched_WithoutLibraryLookup()
    {
        var r = Run(path: "/Items/not-a-guid/Download");
        Assert.False(r.Rewritten);
        Assert.Equal(0, r.IsPhotoCalls);
    }

    [Fact]
    public void Bypass_IsHonoured()
    {
        Assert.False(Run(query: "api_key=x&bypassOptimizer=true").Rewritten);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("HEAD")]
    public void OnlyGet_IsRewritten(string method)
    {
        Assert.False(Run(method: method).Rewritten);
    }

    [Fact]
    public void Disabled_WhenOnTheFlyIsOff_OrViewerOptionIsOff()
    {
        var off = Cfg();
        off.EnableOnTheFlyTranscoding = false;
        Assert.False(Run(cfg: off).Rewritten);

        var viewerOff = Cfg();
        viewerOff.OptimizePhotoViewer = false;
        Assert.False(Run(cfg: viewerOff).Rewritten);
    }

    [Theory]
    [InlineData("/Items/" + Id + "/Download/extra")]
    [InlineData("/Items/" + Id + "/Downloads")]
    [InlineData("/Videos/" + Id + "/Download")]
    [InlineData("/Items/" + Id + "/Images/Primary")]
    public void OtherPaths_DoNotMatch(string path)
    {
        var r = Run(path: path);
        Assert.False(r.Rewritten);
        Assert.Equal(0, r.IsPhotoCalls);
    }

    [Fact]
    public void ZeroCap_StillLowersQuality()
    {
        var cfg = Cfg();
        cfg.MaxClientDimension = 0;
        var r = Run(cfg: cfg);
        Assert.True(r.Rewritten);
        Assert.False(r.Query.ContainsKey("maxWidth"));
        Assert.Equal("60", r.Query["quality"]);
    }
}
