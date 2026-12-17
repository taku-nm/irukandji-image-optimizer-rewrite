using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Irukandji.ImageOptimizer.Configuration;
using Irukandji.ImageOptimizer.Logging;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using SkiaSharp;

namespace Irukandji.ImageOptimizer.Services
{
    /// <summary>One row of the sweep report. Property names are part of the config page contract.</summary>
    public sealed class SweepFileResult
    {
        public string Path { get; init; }
        public long OriginalSize { get; init; }
        public long OptimizedSize { get; init; }
        public string OriginalDim { get; init; }
        public string OptimizedDim { get; init; }
        public string ContentType { get; init; }
        public string NewContentType { get; init; }
        public double FidelityScore { get; init; }
        /// <summary>Saved, DryRun, NotImprovedEnough, Skipped, Error, Purged, DryRunPurged.</summary>
        public string SavedStatus { get; init; }
        public double ReductionPercent { get; init; }
    }

    public sealed class SweepBatchResult
    {
        public List<SweepFileResult> Results { get; init; } = new List<SweepFileResult>();
        public long TotalOriginal { get; set; }
        public long TotalOptimized { get; set; }
        public bool IsDryRun { get; init; }

        /// <summary>startIndex for the next dry-run batch.</summary>
        public int NextIndex { get; set; }
    }

    /// <summary>
    /// Batch recompression of images already on disk. Works in small batches driven by the config page.
    ///
    /// Safety rules:
    /// * a file keeps its format, so its extension always matches its content (Jellyfin and other
    ///   tools pick MIME types from the extension);
    /// * trickplay sheets are never resized (Jellyfin stores tile geometry in its database);
    /// * animated images are never touched;
    /// * writes are atomic (temp file + rename), optionally after a backup with a restore manifest.
    /// </summary>
    public class SweeperService
    {
        public const int BatchSize = 50;
        private const string RegistryFileName = "optimized_registry.txt";
        private const string ManifestFileName = "manifest.txt";
        private const string SweepFolderPrefix = "sweep_";
        private const string RestoredFolderPrefix = "restored_";

        private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".gif" };

        private static readonly string[] UnnecessaryTrickplayParentFolders =
        {
            "behind the scenes", "deleted scenes", "interviews", "scenes",
            "samples", "shorts", "featurettes", "clips", "other", "extras", "trailers"
        };

        // Only one sweep/undo/purge may touch the disk at a time.
        private static readonly SemaphoreSlim DiskLock = new SemaphoreSlim(1, 1);
        private static readonly object FileAppendLock = new object();

        private readonly ILibraryManager _libraryManager;
        private readonly IServerApplicationPaths _appPaths;
        private readonly ImageOptimizerService _optimizer;

        public SweeperService(ILibraryManager libraryManager, IServerApplicationPaths appPaths, ImageOptimizerService optimizer)
        {
            _libraryManager = libraryManager;
            _appPaths = appPaths;
            _optimizer = optimizer;
        }

        private enum FileKind
        {
            Normal,
            Trickplay
        }

        private sealed class Candidate
        {
            public string Path { get; init; }
            public int MaxDimension { get; init; }
            public FileKind Kind { get; init; }
        }

        private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

        public string GetBackupRoot()
        {
            var configured = Config.BackupFolderPath;
            if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
            {
                return configured;
            }

            return Path.Combine(_appPaths.ConfigurationDirectoryPath, "ImageOptimizerBackups");
        }

        private string RegistryPath => Path.Combine(GetBackupRoot(), RegistryFileName);

        /// <summary>Runs one batch. Returns null if another disk operation is already running.</summary>
        public SweepBatchResult RunBatch(bool dryRun, bool backup, int startIndex, string sweepId, CancellationToken cancellationToken)
        {
            if (!DiskLock.Wait(0, cancellationToken))
            {
                return null;
            }

            try
            {
                return RunBatchCore(dryRun, backup, Math.Max(0, startIndex), sweepId, cancellationToken);
            }
            finally
            {
                DiskLock.Release();
            }
        }

        private SweepBatchResult RunBatchCore(bool dryRun, bool backup, int startIndex, string sweepId, CancellationToken cancellationToken)
        {
            var config = Config;
            var registry = LoadRegistry();
            var blacklist = new Blacklist(config);

            // Dry runs never write the registry, so they page with startIndex instead.
            int scanLimit = dryRun ? startIndex + BatchSize : BatchSize;
            var scan = new Scanner(registry, blacklist, scanLimit, dryRun, cancellationToken);

            CollectCandidates(config, scan);

            var batch = scan.Files.Skip(dryRun ? startIndex : 0).Take(BatchSize).ToList();

            string backupDir = null;
            if (!dryRun && backup && batch.Count > 0)
            {
                backupDir = Path.Combine(GetBackupRoot(), SweepFolderPrefix + SanitizeSweepId(sweepId));
                Directory.CreateDirectory(backupDir);
            }

            var results = new ConcurrentBag<SweepFileResult>();
            var processed = new ConcurrentBag<string>();
            long totalOriginal = 0;
            long totalOptimized = 0;

            var parallel = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
                CancellationToken = cancellationToken
            };

            Parallel.ForEach(batch, parallel, candidate =>
            {
                var row = ProcessFile(candidate, config, dryRun, backupDir);
                results.Add(row);
                processed.Add(candidate.Path);
                if (row.SavedStatus == "Saved" || row.SavedStatus == "DryRun")
                {
                    Interlocked.Add(ref totalOriginal, row.OriginalSize);
                    Interlocked.Add(ref totalOptimized, row.OptimizedSize);
                }
            });

            if (!dryRun && !processed.IsEmpty)
            {
                AppendLines(RegistryPath, processed);
            }

            var output = new SweepBatchResult
            {
                IsDryRun = dryRun,
                NextIndex = dryRun ? startIndex + batch.Count : 0,
                TotalOriginal = totalOriginal,
                TotalOptimized = totalOptimized
            };

            // Keep the order stable for the report.
            output.Results.AddRange(results.OrderBy(r => r.Path, StringComparer.Ordinal));

            // Purged trickplay folders are reported once: live runs delete them, dry runs only list them on page one.
            if (!dryRun || startIndex == 0)
            {
                foreach (var (folder, size) in scan.PurgedFolders)
                {
                    output.Results.Add(new SweepFileResult
                    {
                        Path = folder,
                        OriginalSize = size,
                        OptimizedSize = 0,
                        OriginalDim = "N/A",
                        OptimizedDim = "Purged",
                        ContentType = "Folder (Trickplay)",
                        NewContentType = "None",
                        FidelityScore = 100.0,
                        SavedStatus = dryRun ? "DryRunPurged" : "Purged",
                        ReductionPercent = 100.0
                    });
                    output.TotalOriginal += size;
                }
            }

            return output;
        }

        private void CollectCandidates(PluginConfiguration config, Scanner scan)
        {
            if (config.ProcessMetadata)
            {
                scan.AddImagesRecursive(_appPaths.InternalMetadataPath, config.MaxMetadataDimension, FileKind.Normal, skipTrickplayFolders: true);
            }

            if (config.ProcessCollections)
            {
                scan.AddImagesRecursive(Path.Combine(_appPaths.DataPath, "collections"), config.MaxMetadataDimension, FileKind.Normal);
            }

            if (config.ProcessPlaylists)
            {
                scan.AddImagesRecursive(Path.Combine(_appPaths.DataPath, "playlists"), config.MaxMetadataDimension, FileKind.Normal);
            }

            if (config.ProcessSmartlists)
            {
                scan.AddImagesRecursive(Path.Combine(_appPaths.DataPath, "smartlists"), config.MaxMetadataDimension, FileKind.Normal);
            }

            if (config.ProcessLibraryCovers)
            {
                int coverDim = config.ResizeLibraryCovers ? config.LibraryCoversWidth : config.MaxMetadataDimension;
                scan.AddImagesRecursive(_appPaths.DefaultUserViewsPath, coverDim, FileKind.Normal);
            }

            if (config.ProcessUserProfiles)
            {
                scan.AddImagesRecursive(_appPaths.UserConfigurationDirectoryPath, config.MaxAvatarDimension, FileKind.Normal);
            }

            if (config.ProcessTrickplay)
            {
                scan.AddImagesRecursive(_appPaths.TrickplayPath, 0, FileKind.Trickplay);
                scan.AddTrickplayFoldersBelow(_appPaths.InternalMetadataPath);
            }

            var includedLibs = (config.IncludedLibraries ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (includedLibs.Count == 0 && !config.ProcessTrickplay)
            {
                return;
            }

            foreach (var folder in _libraryManager.GetVirtualFolders())
            {
                bool mediaImages = includedLibs.Contains(folder.Name);
                if (!mediaImages && !config.ProcessTrickplay)
                {
                    continue;
                }

                foreach (var location in folder.Locations ?? Array.Empty<string>())
                {
                    scan.ScanMediaLibrary(location, mediaImages, config.ProcessTrickplay, config.PurgeTrickplay, config.MaxMetadataDimension);
                }
            }
        }

        private SweepFileResult ProcessFile(Candidate candidate, PluginConfiguration config, bool dryRun, string backupDir)
        {
            string path = candidate.Path;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string contentType = ExtensionToMime(ext);

            try
            {
                byte[] original = File.ReadAllBytes(path);

                // Trickplay must keep its exact pixel size; everything keeps its format.
                var options = OptimizeOptions.FromConfig(config, candidate.Kind == FileKind.Trickplay ? 0 : candidate.MaxDimension, preserveFormat: true);
                var result = _optimizer.Optimize(original, options);

                var (origW, origH) = ReadDimensions(original);
                string origDim = origW + "x" + origH;

                if (result == null)
                {
                    return Row(path, original.Length, original.Length, origDim, origDim, contentType, contentType, 0, "Skipped");
                }

                long threshold = (long)Math.Ceiling(original.Length * (config.MinImprovementPercentage / 100.0));
                bool improved = result.Data.Length < original.Length && (original.Length - result.Data.Length) >= threshold;
                if (!improved)
                {
                    return Row(path, original.Length, original.Length, origDim, origDim, contentType, contentType, 0, "NotImprovedEnough");
                }

                double fidelity = 0;
                try
                {
                    using var a = SKBitmap.Decode(original);
                    using var b = SKBitmap.Decode(result.Data);
                    if (a != null && b != null)
                    {
                        fidelity = ImageOptimizerService.CalculateFidelityScore(a, b);
                    }
                }
                catch (Exception)
                {
                    // Score is informational only.
                }

                string status = "DryRun";
                if (!dryRun)
                {
                    if (backupDir != null)
                    {
                        string backupName = Guid.NewGuid().ToString("N") + ext;
                        File.WriteAllBytes(Path.Combine(backupDir, backupName), original);
                        AppendLines(Path.Combine(backupDir, ManifestFileName), new[] { backupName + "|" + path });
                    }

                    WriteAtomically(path, result.Data);
                    status = "Saved";
                }

                return Row(
                    path,
                    original.Length,
                    result.Data.Length,
                    origDim,
                    result.Width + "x" + result.Height,
                    contentType,
                    result.ContentType,
                    fidelity,
                    status);
            }
            catch (Exception ex)
            {
                PluginLogger.LogWarning("Sweeper could not process " + path, ex);
                long size = 0;
                try
                {
                    size = new FileInfo(path).Length;
                }
                catch (Exception)
                {
                    // ignore
                }

                return Row(path, size, size, "?", "?", contentType, contentType, 0, "Error");
            }
        }

        private static SweepFileResult Row(string path, long orig, long opt, string origDim, string optDim, string type, string newType, double fidelity, string status)
        {
            return new SweepFileResult
            {
                Path = path,
                OriginalSize = orig,
                OptimizedSize = opt,
                OriginalDim = origDim,
                OptimizedDim = optDim,
                ContentType = type,
                NewContentType = newType,
                FidelityScore = fidelity,
                SavedStatus = status,
                ReductionPercent = orig > 0 && opt < orig ? Math.Round((double)(orig - opt) / orig * 100.0, 1) : 0.0
            };
        }

        /// <summary>Restore the most recent backed-up sweep. Returns null if busy.</summary>
        public object UndoLastSweep()
        {
            if (!DiskLock.Wait(0))
            {
                return null;
            }

            try
            {
                var root = GetBackupRoot();
                if (!Directory.Exists(root))
                {
                    return new { RestoredCount = 0, FailedCount = 0, BackupFolder = string.Empty };
                }

                var latest = new DirectoryInfo(root)
                    .GetDirectories(SweepFolderPrefix + "*")
                    .Where(d => File.Exists(Path.Combine(d.FullName, ManifestFileName)))
                    .OrderByDescending(d => d.LastWriteTimeUtc)
                    .FirstOrDefault();

                if (latest == null)
                {
                    return new { RestoredCount = 0, FailedCount = 0, BackupFolder = string.Empty };
                }

                int restored = 0;
                int failed = 0;
                var restoredPaths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var line in File.ReadAllLines(Path.Combine(latest.FullName, ManifestFileName)))
                {
                    var parts = line.Split('|', 2);
                    if (parts.Length != 2)
                    {
                        continue;
                    }

                    string backupFile = Path.Combine(latest.FullName, Path.GetFileName(parts[0]));
                    string target = parts[1];
                    try
                    {
                        WriteAtomically(target, File.ReadAllBytes(backupFile));
                        restoredPaths.Add(target);
                        restored++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        PluginLogger.LogWarning("Undo could not restore " + target, ex);
                    }
                }

                // Let future sweeps look at the restored files again.
                RemoveFromRegistry(restoredPaths);

                // Mark the folder as used so the next Undo goes one sweep further back. Purge removes it.
                if (failed == 0)
                {
                    Directory.Move(latest.FullName, Path.Combine(root, RestoredFolderPrefix + latest.Name));
                }

                return new { RestoredCount = restored, FailedCount = failed, BackupFolder = latest.Name };
            }
            finally
            {
                DiskLock.Release();
            }
        }

        /// <summary>Delete every sweep backup folder. Returns null if busy.</summary>
        public object PurgeBackups()
        {
            if (!DiskLock.Wait(0))
            {
                return null;
            }

            try
            {
                var root = GetBackupRoot();
                int count = 0;
                long bytes = 0;
                if (Directory.Exists(root))
                {
                    foreach (var dir in new DirectoryInfo(root).GetDirectories())
                    {
                        if (!dir.Name.StartsWith(SweepFolderPrefix, StringComparison.Ordinal)
                            && !dir.Name.StartsWith(RestoredFolderPrefix + SweepFolderPrefix, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        long size = dir.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                        dir.Delete(recursive: true);
                        bytes += size;
                        count++;
                    }
                }

                return new { FolderCount = count, ReclaimedBytes = bytes };
            }
            finally
            {
                DiskLock.Release();
            }
        }

        public object ResetRegistry()
        {
            lock (FileAppendLock)
            {
                if (File.Exists(RegistryPath))
                {
                    File.Delete(RegistryPath);
                }
            }

            return new { Success = true };
        }

        private HashSet<string> LoadRegistry()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(RegistryPath))
                {
                    foreach (var line in File.ReadLines(RegistryPath))
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            set.Add(line.Trim());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                PluginLogger.LogWarning("Could not read sweep registry", ex);
            }

            return set;
        }

        private void RemoveFromRegistry(HashSet<string> paths)
        {
            if (paths.Count == 0)
            {
                return;
            }

            lock (FileAppendLock)
            {
                if (!File.Exists(RegistryPath))
                {
                    return;
                }

                var keep = File.ReadAllLines(RegistryPath).Where(l => !paths.Contains(l.Trim())).ToArray();
                File.WriteAllLines(RegistryPath, keep);
            }
        }

        private static void AppendLines(string file, IEnumerable<string> lines)
        {
            lock (FileAppendLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.AppendAllLines(file, lines, new UTF8Encoding(false));
            }
        }

        /// <summary>Write to a hidden temp file next to the target, then rename over it.</summary>
        internal static void WriteAtomically(string path, byte[] data)
        {
            string dir = Path.GetDirectoryName(path);
            // Leading dot: Jellyfin's library monitor ignores hidden files, so no spurious scans.
            string temp = Path.Combine(dir, "." + Path.GetFileName(path) + ".irukandji-tmp");
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception)
                {
                    // best effort
                }

                throw;
            }
        }

        private static (int Width, int Height) ReadDimensions(byte[] data)
        {
            try
            {
                using var skData = SKData.CreateCopy(data);
                using var codec = SKCodec.Create(skData);
                if (codec == null)
                {
                    return (0, 0);
                }

                var origin = codec.EncodedOrigin;
                bool swap = origin == SKEncodedOrigin.LeftTop || origin == SKEncodedOrigin.RightTop
                    || origin == SKEncodedOrigin.RightBottom || origin == SKEncodedOrigin.LeftBottom;
                return swap ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
            }
            catch (Exception)
            {
                return (0, 0);
            }
        }

        internal static string ExtensionToMime(string ext) => ext switch
        {
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "image/jpeg"
        };

        internal static string SanitizeSweepId(string sweepId)
        {
            var sb = new StringBuilder();
            foreach (char c in sweepId ?? string.Empty)
            {
                if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
                {
                    sb.Append(c);
                }

                if (sb.Length >= 64)
                {
                    break;
                }
            }

            return sb.Length > 0 ? sb.ToString() : DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static bool IsTrickplayFolderName(string name) =>
            name.EndsWith(".trickplay", StringComparison.OrdinalIgnoreCase)
            || name.Equals("trickplay", StringComparison.OrdinalIgnoreCase);

        internal static bool IsUnnecessaryTrickplayFolder(string folderPath)
        {
            var name = Path.GetFileName(folderPath);
            if (string.IsNullOrEmpty(name) || !IsTrickplayFolderName(name))
            {
                return false;
            }

            if (name.EndsWith("-trailer.trickplay", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var segments = folderPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            return segments.Any(s => UnnecessaryTrickplayParentFolders.Contains(s, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Exclusion word list from the settings page.</summary>
        internal sealed class Blacklist
        {
            private readonly string[] _words;
            private readonly StringComparison _comparison;
            private readonly string _location;
            private readonly bool _all;

            public Blacklist(PluginConfiguration config)
            {
                _words = (config.BlacklistWords ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                _comparison = config.BlacklistCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                _location = config.BlacklistMatchLocation;
                _all = config.BlacklistUseAndOperator;
            }

            public bool IsBlocked(string path)
            {
                if (_words.Length == 0)
                {
                    return false;
                }

                return _all ? _words.All(w => Matches(path, w)) : _words.Any(w => Matches(path, w));
            }

            // "anywhere" looks at the whole path (so folder names such as "Extras" work);
            // "start"/"end" look at the file name, where they are meaningful.
            private bool Matches(string path, string word)
            {
                string name = Path.GetFileName(path);
                return _location switch
                {
                    "start" => name.StartsWith(word, _comparison),
                    "end" => Path.GetFileNameWithoutExtension(name).EndsWith(word, _comparison) || name.EndsWith(word, _comparison),
                    _ => path.Contains(word, _comparison)
                };
            }
        }

        /// <summary>Filesystem walk that stops as soon as enough candidates are found.</summary>
        private sealed class Scanner
        {
            private readonly HashSet<string> _registry;
            private readonly Blacklist _blacklist;
            private readonly int _limit;
            private readonly bool _dryRun;
            private readonly CancellationToken _token;
            private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);

            public Scanner(HashSet<string> registry, Blacklist blacklist, int limit, bool dryRun, CancellationToken token)
            {
                _registry = registry;
                _blacklist = blacklist;
                _limit = limit;
                _dryRun = dryRun;
                _token = token;
            }

            public List<Candidate> Files { get; } = new List<Candidate>();

            public List<(string Path, long Size)> PurgedFolders { get; } = new List<(string, long)>();

            private bool Full => Files.Count >= _limit;

            public void AddImagesRecursive(string root, int maxDim, FileKind kind, bool skipTrickplayFolders = false)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    return;
                }

                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0 && !Full)
                {
                    _token.ThrowIfCancellationRequested();
                    var dir = stack.Pop();
                    AddFilesIn(dir, maxDim, kind);

                    foreach (var sub in SafeDirectories(dir).Reverse())
                    {
                        var name = Path.GetFileName(sub);
                        if (skipTrickplayFolders && IsTrickplayFolderName(name))
                        {
                            continue;
                        }

                        stack.Push(sub);
                    }
                }
            }

            /// <summary>Trickplay kept inside the internal metadata folder (metadata/library/xx/id/trickplay).</summary>
            public void AddTrickplayFoldersBelow(string root)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    return;
                }

                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0 && !Full)
                {
                    _token.ThrowIfCancellationRequested();
                    foreach (var sub in SafeDirectories(stack.Pop()))
                    {
                        if (IsTrickplayFolderName(Path.GetFileName(sub)))
                        {
                            AddImagesRecursive(sub, 0, FileKind.Trickplay);
                        }
                        else
                        {
                            stack.Push(sub);
                        }
                    }
                }
            }

            public void ScanMediaLibrary(string root, bool mediaImages, bool trickplay, bool purgeTrickplay, int maxDim)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    return;
                }

                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0 && !Full)
                {
                    _token.ThrowIfCancellationRequested();
                    var dir = stack.Pop();

                    foreach (var sub in SafeDirectories(dir))
                    {
                        if (!IsTrickplayFolderName(Path.GetFileName(sub)))
                        {
                            stack.Push(sub);
                            continue;
                        }

                        if (!trickplay)
                        {
                            continue;
                        }

                        if (purgeTrickplay && IsUnnecessaryTrickplayFolder(sub))
                        {
                            long size = DirectorySize(sub);
                            PurgedFolders.Add((sub, size));
                            if (!_dryRun)
                            {
                                try
                                {
                                    Directory.Delete(sub, recursive: true);
                                }
                                catch (Exception ex)
                                {
                                    PluginLogger.LogWarning("Failed to purge trickplay folder " + sub, ex);
                                }
                            }

                            continue;
                        }

                        AddImagesRecursive(sub, 0, FileKind.Trickplay);
                    }

                    if (mediaImages)
                    {
                        AddFilesIn(dir, maxDim, FileKind.Normal);
                    }
                }
            }

            private void AddFilesIn(string dir, int maxDim, FileKind kind)
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.Ordinal).ToList();
                }
                catch (Exception)
                {
                    return;
                }

                foreach (var f in files)
                {
                    if (Full)
                    {
                        return;
                    }

                    var name = Path.GetFileName(f);
                    if (name.StartsWith(".", StringComparison.Ordinal)
                        || !ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())
                        || _registry.Contains(f)
                        || !_seen.Add(f)
                        || _blacklist.IsBlocked(f))
                    {
                        continue;
                    }

                    Files.Add(new Candidate { Path = f, MaxDimension = maxDim, Kind = kind });
                }
            }

            private static IEnumerable<string> SafeDirectories(string dir)
            {
                try
                {
                    return Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.Ordinal).ToList();
                }
                catch (Exception)
                {
                    return Array.Empty<string>();
                }
            }

            private static long DirectorySize(string dir)
            {
                try
                {
                    return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }
    }
}
