<p align="center">
  <img src="irukandji-logo.jpg" alt="Irukandji Logo">
</p>

# Irukandji - Jellyfin Image Optimizer

A Jellyfin plugin that makes images smaller: on the fly as clients request them, as metadata providers download them, and in batch for images already on disk.

Irukandji are one of the world's smallest (species of) jellyfish, at about 1 cubic centimetre in size. This plugin attempts to make Jellyfin smaller: smaller metadata images, smaller profile images, smaller trickplay images, smaller thumbnails.

**Requires Jellyfin 12.4 or newer** (.NET 10). All image work uses the SkiaSharp build that ships with Jellyfin (3.119.4), so there is nothing else to install.

> **History:** version 1.x (ALPHA) was 100% AI-coded by its original author and targeted Jellyfin 10.11. Version 2.0 is a reviewed rework for Jellyfin 12.4 that fixes several security and data-safety problems. See [IMPROVEMENT_PLAN.md](IMPROVEMENT_PLAN.md) for the full review.

## What it does

### 1. On-the-fly delivery (smaller images to every client)
Jellyfin already resizes, converts to WebP (when the client accepts it) and disk-caches the images it serves. Irukandji steers that engine instead of re-encoding its output:

* **Quality cap.** The web client asks for `quality=96`, and a missing `quality` means 100 to Jellyfin. Irukandji lowers it to your setting (default JPEG 75 / WebP 60).
* **Size cap.** Requests with no size, or a size larger than your cap (default 1920 px longest side), are scaled down proportionally.
* **Client profiles.** Each request gets the caps of its client, picked from the user agent:
  * **TV** (webOS, Tizen, HbbTV, Android TV, Fire TV, BRAVIA, Chromecast, Roku, Apple TV, consoles): images fit inside 3840×2160 and are never upscaled (a 3:2 photo becomes 3240×2160), quality 85. Checked before mobile, because many TV user agents also say "Android".
  * **Mobile** (phones and tablets): lower quality and a smaller cap (default 50 / 45 / 720 px).
  * **Desktop**: everything else (default 75 / 60 / 1920 px).

  Responses carry `Vary: User-Agent` so reverse proxies cache correctly.
* **Photo viewer.** For users who may download, the web client opens photos through `/Items/{id}/Download`, which sends the original file. When the browser loads that link as an image, Irukandji serves the photo through Jellyfin's image engine with the caps of the client's profile. An image load is recognised by:
  * `Sec-Fetch-Dest: image`, which browsers send on HTTPS and localhost; or
  * on plain HTTP, where browsers send no `Sec-Fetch-*` headers (for example the webOS TV app on the LAN), an `Accept` header that starts with `image/` and contains no `text/html`. This only counts for requests that carry a valid Jellyfin token, so anonymous access is exactly as before.

  The viewer's download button, `fetch()` calls (`Accept: */*`, such as a zoom script that swaps in the original), and the Android and iOS apps' downloads still get the original file. Setting: *Optimise photos opened in the viewer* (default on).
* **Trickplay tiles** (optional, off by default): scrubbing-preview sheets are recompressed after Jellyfin has authorised the request. They keep their exact pixel size, and results are cached in memory.

There is no second decode/encode and no extra memory cache, and Jellyfin's own cache keeps working.

Measured on a Jellyfin 12.4.0 server:

| Request | Without plugin | With plugin |
|---|---|---|
| Web poster card 297×446, JPEG | 41.0 KB | 15.7 KB |
| Web poster card 297×446, WebP | 25.7 KB | 10.0 KB |
| Full poster (2000×3000 source), desktop | 1.10 MB | 104 KB (1280×1920 WebP) |
| Full poster, phone | 1.10 MB | 17 KB (480×720 WebP) |
| Photo opened in the web viewer (6000×4000 JPEG) | 4.51 MB | 125 KB (1920×1280 WebP) |
| Same photo, phone | 4.51 MB | 20 KB (720×480 WebP) |
| Same photo, viewer's download button | 4.51 MB | 4.51 MB (original, byte-identical) |
| 6192×4128 photo in the viewer on an LG webOS TV over plain HTTP | 4.11 MB | 411 KB (3240×2160 WebP) |

### 2. Metadata downloads and uploads
* Artwork downloaded by metadata providers is resized to the metadata cap (default 1920 px) and re-encoded before Jellyfin saves it. Opaque PNGs become JPEG unless the JPEG would be bigger. Transparent images become WebP (or stay PNG). Jellyfin names the file from the new content type, so extensions always match.
* Profile pictures uploaded by users are capped at 512 px. Images uploaded by admins through the item image editor use the metadata cap.
* EXIF orientation is applied, so phone photos do not end up sideways.
* Animated GIF/WebP files are never touched.

### 3. Library sweeper (batch)
Recompresses images already on disk: metadata, collections, playlists, smart playlists, library covers, user profile pictures, trickplay, and (opt-in, per library) images inside your media folders.

* **Files keep their format.** A `.png` stays a PNG and a `.jpg` stays a JPEG, so nothing that relies on file extensions breaks.
* **Trickplay is never resized**, only re-encoded at the same size. Jellyfin stores tile geometry in its database.
* Results smaller by less than *Min Gain* (default 5%) are discarded.
* **Dry run** shows what would change without writing anything.
* **Backups + Undo.** With a backup folder configured, originals are saved per sweep with a manifest. *Undo* restores the most recent sweep byte-for-byte; *Purge* deletes backups.
* Writes are atomic (temp file + rename), so a crash never leaves a half-written image.
* Optional: delete trickplay folders for trailers/extras/featurettes.

> The sweeper modifies files. Back up first, dry-run second, and only then run it for real, especially for media folders, which may contain scans you care about.

### 4. Test bench
Upload an image, or search a movie through your metadata providers, and see original vs. optimised side by side with size, dimensions, time and a fidelity score. A benchmark button compares home-screen image weight with and without the plugin.

## Installation

### From a plugin repository (recommended)
1. Dashboard → Plugins → Repositories → **+**
2. URL: `https://github.com/taku-nm/irukandji-image-optimizer-rewrite/releases/latest/download/manifest.json` (the `manifest.json` attached to the latest GitHub release built by CI).
3. Catalog → *Irukandji Image Optimizer* → Install, then restart Jellyfin.

### Manually
1. Download `irukandji-image-optimizer_<version>.zip` from the release (or build it, below).
2. Unzip into `<jellyfin data>/plugins/Irukandji Image Optimizer_<version>/` (for Docker usually `/config/plugins/...`).
3. Restart Jellyfin.

**Upgrading from 1.x (ALPHA):** delete the old plugin folder first. Your settings are kept (same plugin id). Images the 1.x sweeper converted in place may have a mismatched extension (for example, JPEG data inside `poster.png`). 2.0 will not create new mismatches, but does not repair old ones.

Settings live under Dashboard → Plugins → Irukandji Image Optimizer. Only administrators can open the page or call its API.

## Building

```bash
dotnet test
```

```bash
build/package.sh
```

`package.sh` writes `artifacts/irukandji-image-optimizer_<version>.zip` (the DLL + `meta.json`) and `artifacts/manifest.json`. Pass the release download URL as the first argument to set `sourceUrl` in the manifest. The GitHub workflow in `.github/workflows/build.yml` runs the tests on every push and attaches both files to a release when a `v*` tag is pushed.

The version number lives in `build.yaml` and `Directory.Build.props`.

## Project layout

| Path | Purpose |
|---|---|
| `src/Irukandji.ImageOptimizer/Plugin.cs` | Plugin entry point, settings page registration |
| `src/.../PluginServiceRegistrator.cs` | DI registration: middleware, image service, metadata download handler |
| `src/.../Middleware/ImageRequestRewriter.cs` | Route matching, mobile detection, query rewriting (pure, unit tested) |
| `src/.../Middleware/ImageOptimizerMiddleware.cs` | Applies the rewrite; trickplay recompression; upload optimisation |
| `src/.../Middleware/ImageOptimizationHandler.cs` | Recompresses artwork downloaded by Jellyfin's default HttpClient |
| `src/.../Services/ImageOptimizerService.cs` | Decode / resize / orient / encode pipeline (SkiaSharp) |
| `src/.../Services/SweeperService.cs` | Batch sweeper, backups, undo, purge |
| `src/.../Api/ImageOptimizerController.cs` | Admin-only REST API used by the settings page |
| `src/.../Configuration/` | Settings model and settings page |
| `tests/` | xUnit tests |

## Known limitations

* Skia cannot write progressive JPEGs; the *Progressive* setting is ignored.
* For clients that do not accept WebP, Jellyfin keeps PNG sources as PNG, so the quality cap does not shrink them. The size cap still applies. (All current browsers accept WebP.)
* Photo viewer: a client that sends neither `Sec-Fetch-Dest` nor an image `Accept` header still gets the original file when opening a photo through `/Download`. Users without the download right are not affected: their viewer already uses the image endpoint, which is capped.
* AVIF output is not offered: the Skia build in Jellyfin 12.4 has no AVIF encoder.

## License

MIT, see [LICENSE](LICENSE). Note that Jellyfin itself and its NuGet packages are GPL-3.0.
