using System;
using MediaBrowser.Model.Plugins;

namespace Irukandji.ImageOptimizer.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        // Core Engine Controls
        public bool EnableOnTheFlyTranscoding { get; set; } = true;
        public bool EnableMetadataAvatarTranscoding { get; set; } = true;

        /// <summary>
        /// Re-encode trickplay tile sheets as they are served. Costs CPU on first view of each tile;
        /// results are cached in memory. Off by default.
        /// </summary>
        public bool EnableTrickplayRecompression { get; set; } = false;

        /// <summary>
        /// Serve photos opened in the web client's viewer (which loads <c>/Items/{id}/Download</c> as an image)
        /// through Jellyfin's image engine with the usual caps. Real downloads still get the original file.
        /// </summary>
        public bool OptimizePhotoViewer { get; set; } = true;

        // General Controls
        public bool LogCodecWarnings { get; set; } = true;
        public bool ConvertPngToJpg { get; set; } = true;
        public bool ConvertToWebpForTransparent { get; set; } = true;
        public bool EnableInSidebar { get; set; } = false;

        // JPEG Config
        public int JpegQuality { get; set; } = 75;

        /// <summary>Kept for config compatibility. Skia's JPEG encoder cannot write progressive JPEGs, so this is ignored.</summary>
        public bool JpegProgressive { get; set; } = true;

        // WebP Config
        public int WebpQuality { get; set; } = 60;
        public bool WebpLossless { get; set; } = false;

        // PNG Config
        public int PngCompressionLevel { get; set; } = 6; // 0-9

        // Dimensional limits
        public int MaxMetadataDimension { get; set; } = 1920;
        public int MaxAvatarDimension { get; set; } = 512;

        /// <summary>Longest side served to non-mobile clients by the on-the-fly engine (0 = no cap).</summary>
        public int MaxClientDimension { get; set; } = 1920;

        // Client Profiling Settings
        public bool EnableClientProfiling { get; set; } = true;
        public int MobileJpegQuality { get; set; } = 50;
        public int MobileWebpQuality { get; set; } = 45;
        public int MobileMaxDimension { get; set; } = 720;

        // TV profile (TVs, set-top boxes, consoles): fit inside TvMaxWidth x TvMaxHeight (4K by default), never upscale.
        public int TvMaxWidth { get; set; } = 3840;
        public int TvMaxHeight { get; set; } = 2160;
        public int TvJpegQuality { get; set; } = 85;
        public int TvWebpQuality { get; set; } = 85;

        /// <summary>Photo viewer on TVs: ask Jellyfin for JPEG instead of WebP (in case the TV decodes JPEG faster).</summary>
        public bool TvPreferJpeg { get; set; } = false;

        // Sweeper Backups
        public bool BackupBeforeSweep { get; set; } = true;
        public int MinImprovementPercentage { get; set; } = 5;
        public string BackupFolderPath { get; set; } = string.Empty;

        // Exclusion matching parameters
        public string BlacklistWords { get; set; } = string.Empty;
        public bool BlacklistCaseSensitive { get; set; } = false;
        public string BlacklistMatchLocation { get; set; } = "anywhere"; // "anywhere", "start", "end"
        public bool BlacklistUseAndOperator { get; set; } = false;

        // Sweeper Areas to Process
        public bool ProcessMetadata { get; set; } = true;
        public bool ProcessCollections { get; set; } = true;
        public bool ProcessPlaylists { get; set; } = true;
        public bool ProcessSmartlists { get; set; } = false;
        public bool ProcessLibraryCovers { get; set; } = false;
        public bool ProcessUserProfiles { get; set; } = false;
        public bool ProcessTrickplay { get; set; } = false;

        // Purge unnecessary trickplay folders
        public bool PurgeTrickplay { get; set; } = false;

        // Library covers resize configs
        public bool ResizeLibraryCovers { get; set; } = false;
        public int LibraryCoversWidth { get; set; } = 500;

        // Media libraries included paths
        public string IncludedLibraries { get; set; } = string.Empty;

        /// <summary>
        /// Clamp every numeric setting into a range the encoders accept, so a hand-edited XML file
        /// or a bad form value cannot produce broken images.
        /// </summary>
        public void Normalize()
        {
            JpegQuality = Math.Clamp(JpegQuality, 1, 100);
            WebpQuality = Math.Clamp(WebpQuality, 1, 100);
            MobileJpegQuality = Math.Clamp(MobileJpegQuality, 1, 100);
            MobileWebpQuality = Math.Clamp(MobileWebpQuality, 1, 100);
            TvJpegQuality = Math.Clamp(TvJpegQuality, 1, 100);
            TvWebpQuality = Math.Clamp(TvWebpQuality, 1, 100);
            PngCompressionLevel = Math.Clamp(PngCompressionLevel, 0, 9);
            MinImprovementPercentage = Math.Clamp(MinImprovementPercentage, 0, 99);

            MaxMetadataDimension = ClampDimension(MaxMetadataDimension);
            MaxAvatarDimension = ClampDimension(MaxAvatarDimension);
            MaxClientDimension = ClampDimension(MaxClientDimension);
            MobileMaxDimension = ClampDimension(MobileMaxDimension);
            TvMaxWidth = ClampDimension(TvMaxWidth);
            TvMaxHeight = ClampDimension(TvMaxHeight);
            LibraryCoversWidth = ClampDimension(LibraryCoversWidth);

            if (BlacklistMatchLocation != "start" && BlacklistMatchLocation != "end")
            {
                BlacklistMatchLocation = "anywhere";
            }

            BackupFolderPath ??= string.Empty;
            BlacklistWords ??= string.Empty;
            IncludedLibraries ??= string.Empty;
        }

        // 0 means "no limit"; otherwise keep within something sane (64px .. 16K).
        private static int ClampDimension(int value) => value <= 0 ? 0 : Math.Clamp(value, 64, 16384);
    }
}
