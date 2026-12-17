using Irukandji.ImageOptimizer.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Moq;
using SkiaSharp;
using Xunit;

namespace Irukandji.ImageOptimizer.Tests;

public sealed class SweeperServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "irukandji-tests-" + Guid.NewGuid().ToString("N"));
    private readonly SweeperService _sweeper;

    public SweeperServiceTests()
    {
        Directory.CreateDirectory(_root);
        var paths = new Mock<IServerApplicationPaths>();
        paths.SetupGet(p => p.InternalMetadataPath).Returns(Dir("metadata"));
        paths.SetupGet(p => p.DataPath).Returns(Dir("data"));
        paths.SetupGet(p => p.TrickplayPath).Returns(Dir("data", "trickplay"));
        paths.SetupGet(p => p.DefaultUserViewsPath).Returns(Dir("root", "default"));
        paths.SetupGet(p => p.UserConfigurationDirectoryPath).Returns(Dir("config", "users"));
        paths.SetupGet(p => p.ConfigurationDirectoryPath).Returns(Dir("config"));

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>());

        // Plugin.Instance is null in tests, so SweeperService uses default settings:
        // metadata/collections/playlists on, trickplay off, 1920px metadata cap.
        _sweeper = new SweeperService(library.Object, paths.Object, new ImageOptimizerService());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Dir(params string[] parts)
    {
        var d = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(d);
        return d;
    }

    private string WriteImage(string dir, string name, int w, int h, SKEncodedImageFormat format, int quality = 100)
    {
        using var bmp = TestImages.NoisyBitmap(w, h, seed: name.GetHashCode());
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, TestImages.Encode(bmp, format, quality));
        return path;
    }

    private static SKEncodedImageFormat FormatOf(string path)
    {
        using var codec = SKCodec.Create(path);
        return codec.EncodedFormat;
    }

    [Fact]
    public void LiveSweep_KeepsFormats_Backs_Up_And_UndoRestoresBytes()
    {
        var meta = Dir("metadata", "library", "ab", "abcdef");
        var poster = WriteImage(meta, "poster.png", 2400, 1600, SKEncodedImageFormat.Png);
        var backdrop = WriteImage(meta, "backdrop.jpg", 3000, 2000, SKEncodedImageFormat.Jpeg);
        // Trickplay inside metadata must NOT be picked up by the metadata pass (and never resized).
        var tp = WriteImage(Dir("metadata", "library", "ab", "abcdef", "trickplay", "320 - 10x10"), "0.jpg", 3200, 1800, SKEncodedImageFormat.Jpeg);

        var posterBytes = File.ReadAllBytes(poster);
        var backdropBytes = File.ReadAllBytes(backdrop);
        var tpBytes = File.ReadAllBytes(tp);

        // Dry run changes nothing.
        var dry = _sweeper.RunBatch(dryRun: true, backup: true, startIndex: 0, sweepId: "dry", CancellationToken.None);
        Assert.Equal(2, dry.Results.Count);
        Assert.All(dry.Results, r => Assert.Equal("DryRun", r.SavedStatus));
        Assert.Equal(posterBytes, File.ReadAllBytes(poster));
        Assert.Equal(2, dry.NextIndex);

        var live = _sweeper.RunBatch(dryRun: false, backup: true, startIndex: 0, sweepId: "s1", CancellationToken.None);
        Assert.Equal(2, live.Results.Count);
        Assert.All(live.Results, r => Assert.Equal("Saved", r.SavedStatus));

        // Extension still matches content; size capped at 1920.
        Assert.Equal(SKEncodedImageFormat.Png, FormatOf(poster));
        Assert.Equal(SKEncodedImageFormat.Jpeg, FormatOf(backdrop));
        using (var codec = SKCodec.Create(backdrop))
        {
            Assert.Equal(1920, codec.Info.Width);
        }

        Assert.Equal(tpBytes, File.ReadAllBytes(tp));
        Assert.Empty(Directory.GetFiles(meta, ".*"));   // no temp files left behind

        // Second run: everything is in the registry.
        var again = _sweeper.RunBatch(dryRun: false, backup: true, startIndex: 0, sweepId: "s2", CancellationToken.None);
        Assert.Empty(again.Results);

        // Undo restores the originals byte-for-byte.
        dynamic undo = _sweeper.UndoLastSweep();
        Assert.Equal(2, (int)undo.RestoredCount);
        Assert.Equal(posterBytes, File.ReadAllBytes(poster));
        Assert.Equal(backdropBytes, File.ReadAllBytes(backdrop));

        // Restored files are eligible again.
        var dry2 = _sweeper.RunBatch(dryRun: true, backup: false, startIndex: 0, sweepId: null, CancellationToken.None);
        Assert.Equal(2, dry2.Results.Count);

        // Nothing left to undo; purge cleans up the used backup.
        dynamic undo2 = _sweeper.UndoLastSweep();
        Assert.Equal(0, (int)undo2.RestoredCount);
        dynamic purge = _sweeper.PurgeBackups();
        Assert.Equal(1, (int)purge.FolderCount);
    }

    [Fact]
    public void AlreadyCompressedImages_AreNotRewritten()
    {
        var dir = Dir("data", "collections", "Box");
        var small = WriteImage(dir, "poster.jpg", 300, 450, SKEncodedImageFormat.Jpeg, quality: 30);
        var before = File.ReadAllBytes(small);

        var live = _sweeper.RunBatch(dryRun: false, backup: false, startIndex: 0, sweepId: "x", CancellationToken.None);

        Assert.Single(live.Results);
        Assert.Equal("NotImprovedEnough", live.Results[0].SavedStatus);
        Assert.Equal(before, File.ReadAllBytes(small));
    }

    [Fact]
    public void AnimatedGif_IsSkipped_AndRegistered()
    {
        var dir = Dir("data", "playlists", "Mix");
        var gif = Path.Combine(dir, "folder.gif");
        File.WriteAllBytes(gif, TestImages.AnimatedGif());

        var live = _sweeper.RunBatch(dryRun: false, backup: false, startIndex: 0, sweepId: "x", CancellationToken.None);
        Assert.Equal("Skipped", Assert.Single(live.Results).SavedStatus);
        Assert.Equal(TestImages.AnimatedGif(), File.ReadAllBytes(gif));

        Assert.Empty(_sweeper.RunBatch(dryRun: false, backup: false, startIndex: 0, sweepId: "x", CancellationToken.None).Results);
    }

    [Theory]
    [InlineData("/media/Movies/Film (2020)/extras/Making of.trickplay", true)]
    [InlineData("/media/Movies/Film (2020)/Film-trailer.trickplay", true)]
    [InlineData("/media/Movies/Film (2020)/Film.trickplay", false)]
    [InlineData("/media/Movies/Film (2020)/poster", false)]
    public void UnnecessaryTrickplayFolders(string path, bool expected)
    {
        Assert.Equal(expected, SweeperService.IsUnnecessaryTrickplayFolder(path));
    }

    [Theory]
    [InlineData("20261217_abc", "20261217_abc")]
    [InlineData("../../etc", "etc")]
    [InlineData("a/b\\c:d", "abcd")]
    public void SweepIdIsSanitised(string input, string expected)
    {
        Assert.Equal(expected, SweeperService.SanitizeSweepId(input));
    }
}
