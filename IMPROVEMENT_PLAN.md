# Irukandji Image Optimizer: review and improvement plan

Review of `TheDMV2/Irukandji-Image-Optimizer-ALPHA` at commit `43543b6`, with a rework that makes it deployable on Jellyfin 12.4+.

## 1. Findings in the original code

Severity: **Critical** = exploitable or destroys data; **High** = wrong output for many users; **Medium** = wrong in edge cases or wasteful; **Low** = hygiene.

| # | Severity | Finding |
|---|---|---|
| 1 | Critical | **The plugin API had no authorisation.** `ImageOptimizerController` had no `[Authorize]`, so anyone who could reach the server, without logging in, could: create directories and write files anywhere the Jellyfin user can (`Path/Test`); make the server fetch any URL and return the body base64-encoded (`Metadata/Test`, a full-read SSRF into the LAN or cloud metadata endpoints); and start live sweeps that rewrite or delete files (`Sweeper/Run`, trickplay purge). |
| 2 | Critical | **The sweeper changed file formats in place without changing extensions.** Opaque `poster.png` files were overwritten with JPEG bytes, transparent PNGs with WebP. Jellyfin and other tools take the MIME type from the extension, so this produced mislabelled files. |
| 3 | Critical | **The sweeper resized trickplay sheets** (1920 px cap on 3200 px-wide sheets, including trickplay inside `metadata/`, which the metadata pass also walked). Jellyfin stores tile geometry in its database, so scrubbing previews broke. |
| 4 | High | **On-the-fly cache key ignored size parameters.** The key was path + tag only, so a 300 px card and a full-size request shared one cache entry: whichever came first was served for both. |
| 5 | High | **The "direct disk bypass" ignored the requested size.** It served the full original (only `maxWidth` was read), so `fillWidth/fillHeight` card requests got 1920 px images. This made traffic *bigger* and bypassed Jellyfin's own resize cache. |
| 6 | High | **Wrong format selection.** `acceptsWebp && (ConvertToWebpForTransparent \|\| ConvertPngToJpg \|\| …)` sent every image as WebP with default settings, contradicting the settings page. |
| 7 | High | **Undo / Purge / Reset buttons called endpoints that did not exist** (`Sweeper/Undo`, `Sweeper/Purge`, `Sweeper/ResetRegistry`). Backups could not be restored through the UI. |
| 8 | High | **Live sweeps created one backup folder per 50-file batch**, so even a working Undo of the "latest" backup would only have restored the last batch. |
| 9 | High | **Trickplay responses were served from the in-memory cache before authentication ran** (the middleware sits in front of the auth pipeline). |
| 10 | Medium | Dry-run paging re-reported purge-candidate folders in every batch, so with any purge candidate the UI looped forever. `startIndex` was also offset by those rows. |
| 11 | Medium | Files that threw during processing were never recorded, so they were retried every batch, and a batch of only failures ended the sweep early. |
| 12 | Medium | Animated GIFs were flattened to their first frame. |
| 13 | Medium | EXIF orientation was dropped on re-encode, leaving phone photos (avatars) sideways. |
| 14 | Medium | Avatar upload interception read the body as raw image bytes, but Jellyfin's upload endpoints take **base64**, so it never did anything. |
| 15 | Medium | The download handler was attached to **every** `HttpClient` in the server, not just the one used for artwork. |
| 16 | Medium | Android TV, Fire TV and other TV boxes matched "Android" and got the 720 px / quality-20 phone profile. |
| 17 | Medium | `JpegProgressive`, `WebpLossless` and `PngCompressionLevel` were shown in the UI but never used. WebP quality was silently capped at 80. |
| 18 | Medium | Non-atomic writes (`File.WriteAllBytes` over the original): a crash mid-write corrupted the image. |
| 19 | Medium | The sweeper ran with `MaxDegreeOfParallelism = ProcessorCount` inside a web request; nothing stopped two sweeps running at once. |
| 20 | Low | The repo committed `bin/`, `obj/`, three copies of the DLL, and a second copy of every source file at the root (the csproj globbed both, so it did not build). |
| 21 | Low | `AssemblyResolve` hack in a `[ModuleInitializer]`; the build copied Jellyfin and Skia assemblies; hard-coded `/config/...` paths. |
| 22 | Low | Private log files under the config folder instead of Jellyfin's log. |

## 2. What was changed (v2.0.0.0)

**Platform**
* Targets `net10.0` with `Jellyfin.Controller`/`Jellyfin.Model` 12.4.0 and SkiaSharp 3.119.4, the version Jellyfin 12.4 bundles (checked against `jellyfin/Directory.Packages.props` at the 12.4.0 commit). All three are `ExcludeAssets=runtime`, so only `Irukandji.ImageOptimizer.dll` ships.
* `targetAbi` 12.4.0.0. Removed the `AssemblyResolve` hack. Paths come from `IServerApplicationPaths`. Logging goes through Jellyfin's `ILogger`.

**Security (fixes 1, 9)**
* The whole controller requires `Policies.RequiresElevation` (administrators). `Metadata/Test` accepts only absolute http(s) URLs, uses a separate HttpClient and enforces a 64 MB cap. `Path/Test` requires an absolute path.
* Trickplay recompression now runs *after* Jellyfin's authorisation. The cache is consulted only once Jellyfin has produced a 200 response.

**On-the-fly engine, redesigned (fixes 4, 5, 6, 16)**
* No more decoding and re-encoding of Jellyfin's output. The middleware rewrites the image request's query string (`quality`, and `maxWidth/maxHeight/fillWidth/fillHeight/width/height` scaled proportionally) before Jellyfin handles it. Jellyfin does the resize, WebP negotiation and disk caching, so there is no double encode, no generation loss, and no private memory cache to get wrong.
* New *Desktop size cap* setting (default 1920). Mobile detection excludes TV and set-top user agents. Adds `Vary: User-Agent`.
* All of Jellyfin's image GET routes are covered (Items, Persons, Artists, Genres, MusicGenres, Studios, UserImage, legacy Users routes), including a server `BaseUrl` prefix.

**Image pipeline (fixes 12, 13, 17)**
* Detects the format from content, not the declared MIME type. Skips animated images. Applies EXIF orientation (all 8 cases tested). Uses a Mitchell filter for the final resize step. Guards against decompression bombs (64 MB / 200 MP).
* Honours WebP lossless and PNG zlib level. Progressive JPEG is marked unsupported in the UI.
* When converting a format does not help (flat graphics where PNG beats JPEG), it falls back to the source format, which still benefits from the resize.

**Uploads and downloads (fixes 14, 15)**
* Uploads: base64 bodies are decoded, optimised and re-encoded, and `Content-Type` is updated so Jellyfin names the file correctly.
* Downloads: the handler is attached only to `NamedClient.Default`, which `ProviderManager.SaveImage` uses. It only touches responses labelled as JPEG, PNG or WebP.

**Sweeper (fixes 2, 3, 7, 8, 10, 11, 18, 19)**
* Keeps the format. Trickplay is never resized, and the metadata pass skips trickplay folders. Atomic writes. One backup folder per sweep (the UI sends a `sweepId`).
* Implemented `Undo` (restores the newest sweep, removes the restored files from the registry, and marks the folder as used so the next Undo goes one sweep further back), `Purge` and `ResetRegistry`.
* Server-driven dry-run paging (`NextIndex`). Purge rows are reported once. Errors and skipped files are registered so they do not loop.
* A global lock prevents concurrent sweep, undo and purge (HTTP 409). Parallelism is half the cores.

**Repo, build and release (fixes 20–22)**
* `src/` + `tests/` layout, solution file and `.gitignore`. Build artefacts removed from git.
* `build/package.sh` produces the install zip (DLL + `meta.json`) and a Jellyfin repository `manifest.json`.
* GitHub Actions runs the tests on every push and publishes a release for `v*` tags.

## 3. Verification

* **Unit and integration tests:** 69 xUnit tests, all passing. They cover format choice, resize maths, all 8 EXIF orientations, animated GIF skip, garbage input, PNG fallback, the fidelity score, route matching, query rewriting (web-client card, WebP, mobile, legacy route, bypass, cap 0), mobile/TV user agents, and a full sweep → registry → undo (byte-identical) → purge cycle on a temp directory.
* **Live test on the official `jellyfin/jellyfin:12.4` image (server 12.4.0):**
  * Plugin loads; the settings page renders in the 12.4 web UI, and edits save through it.
  * Anonymous → 401 and non-admin → 403 on every plugin endpoint; admin → 200.
  * Image requests: web card 41.0 → 15.7 KB (JPEG) and 25.7 → 10.0 KB (WebP); full poster 1.10 MB → 104 KB desktop / 17 KB phone; Fire TV served as desktop.
  * Avatar upload 2000×3000 / 1.1 MB → stored 341×512 / 21 KB.
  * Provider download (`RemoteImages/Download`): photo PNG 3.2 MB → `banner.jpg` 1280×1920 / 164 KB; flat 4K PNG → `landscape.png` 1920×1080 / 369 KB.
  * Trickplay: 401 without auth, 3200×1800 kept, 49.7 → 44.7 KB, second hit served from cache.
  * Live media-folder sweep: poster.jpg 1.10 MB → 164 KB (still JPEG), backdrop.png 727 → 369 KB (still PNG). Undo restored both byte-for-byte (md5 verified). Purge and Reset work.
* **Not tested:** real internet metadata providers (the test server had no internet; the same code path was exercised with a local HTTP server), Windows hosts, and non-web clients such as the Android TV, Swiftfin and Kodi apps.

## 4. Recommended next steps

1. **Run a staging rollout** on a copy of a real server: dry-run the sweeper with media folders off, check images in the web UI and in two or three native clients, then enable live sweeps with backups.
2. **Repair tool for 1.x damage:** detect images whose content does not match their extension (left by the ALPHA sweeper) and fix them by renaming plus refreshing the item's image, or by re-encoding into the extension's format.
3. **Move the sweeper to a Jellyfin scheduled task** (`IScheduledTask`) so large libraries do not depend on an open browser tab, with progress reporting.
4. **Opaque-PNG → JPEG for non-WebP clients:** look up whether the stored image is opaque (cached by path and mtime) and add `format=jpg` in the rewrite.
5. **Refresh image metadata after a sweep:** update Jellyfin's stored image dimensions and blurhash for rewritten files, instead of waiting for the next metadata refresh.
6. **AVIF** once Jellyfin's Skia build ships an encoder.
7. **Licensing:** the repository is MIT but links GPL-3.0 Jellyfin packages. The owner should decide whether to relicense to GPL-3.0 like most Jellyfin plugins.
