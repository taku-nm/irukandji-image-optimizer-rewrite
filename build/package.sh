#!/usr/bin/env bash
# Builds the plugin and produces:
#   artifacts/irukandji-image-optimizer_<version>.zip   (install zip: dll + meta.json)
#   artifacts/manifest.json                             (plugin repository manifest for Jellyfin)
# Usage: build/package.sh [download-base-url]
#   download-base-url: where the zip will be hosted, e.g.
#   https://github.com/<owner>/<repo>/releases/download/v2.0.0.0
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$ROOT/src/Irukandji.ImageOptimizer/Irukandji.ImageOptimizer.csproj"
OUT="$ROOT/artifacts"
BASE_URL="${1:-https://github.com/taku-nm/irukandji-image-optimizer-rewrite/releases/download/v__VERSION__}"

VERSION="$(sed -n 's/^version: *"\(.*\)"/\1/p' "$ROOT/build.yaml")"
TARGET_ABI="$(sed -n 's/^targetAbi: *"\(.*\)"/\1/p' "$ROOT/build.yaml")"
GUID="$(sed -n 's/^guid: *"\(.*\)"/\1/p' "$ROOT/build.yaml")"
OWNER="$(sed -n 's/^owner: *"\(.*\)"/\1/p' "$ROOT/build.yaml")"
NAME="Irukandji Image Optimizer"
BASE_URL="${BASE_URL//__VERSION__/$VERSION}"
TIMESTAMP="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

rm -rf "$OUT"
mkdir -p "$OUT/plugin"

dotnet publish "$PROJECT" -c Release -o "$OUT/publish" -p:Version="$VERSION" --nologo -v quiet
cp "$OUT/publish/Irukandji.ImageOptimizer.dll" "$OUT/plugin/"

cat > "$OUT/plugin/meta.json" <<JSON
{
  "category": "General",
  "changelog": "See README.md",
  "description": "Recompresses and right-sizes Jellyfin images on the fly and in batch.",
  "guid": "$GUID",
  "name": "$NAME",
  "overview": "Smaller images for Jellyfin.",
  "owner": "$OWNER",
  "targetAbi": "$TARGET_ABI",
  "timestamp": "$TIMESTAMP",
  "version": "$VERSION",
  "status": "Active",
  "autoUpdate": true,
  "assemblies": [ "Irukandji.ImageOptimizer.dll" ]
}
JSON

ZIP="irukandji-image-optimizer_${VERSION}.zip"
(cd "$OUT/plugin" && zip -q -X "$OUT/$ZIP" Irukandji.ImageOptimizer.dll meta.json)
CHECKSUM="$(md5sum "$OUT/$ZIP" | cut -d' ' -f1)"

cat > "$OUT/manifest.json" <<JSON
[
  {
    "guid": "$GUID",
    "name": "$NAME",
    "description": "Recompresses and right-sizes Jellyfin images on the fly and in batch.",
    "overview": "Smaller images for Jellyfin.",
    "owner": "$OWNER",
    "category": "General",
    "versions": [
      {
        "version": "$VERSION",
        "changelog": "Jellyfin 12.4 support, security and safety fixes. See README.md.",
        "targetAbi": "$TARGET_ABI",
        "sourceUrl": "$BASE_URL/$ZIP",
        "checksum": "$CHECKSUM",
        "timestamp": "$TIMESTAMP"
      }
    ]
  }
]
JSON

rm -rf "$OUT/publish"
echo "Built $OUT/$ZIP (md5 $CHECKSUM)"
echo "Manifest: $OUT/manifest.json"
