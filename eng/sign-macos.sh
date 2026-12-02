#!/usr/bin/env bash
# Build, sign and notarize the macOS binaries, then package them like the release workflow does.
#
#   eng/sign-macos.sh <version> [notary-profile]
#
# Needs a "Developer ID Application" certificate in the keychain and a notarytool profile
# (default name "amr-notary") created once with:
#   xcrun notarytool store-credentials amr-notary --apple-id <you@example.com> --team-id <TEAMID>
# Set AMR_SIGN_IDENTITY to pick a certificate when more than one Developer ID is installed.
# Output: dist/release/amr-<version>-osx-{arm64,x64}.tar.gz
set -euo pipefail

version="${1:?usage: eng/sign-macos.sh <version> [notary-profile]}"
profile="${2:-amr-notary}"
root="$(cd "$(dirname "$0")/.." && pwd)"
entitlements="$root/packaging/macos/amr.entitlements"
out="$root/dist/release"
identity="${AMR_SIGN_IDENTITY:-$(security find-identity -v -p codesigning | sed -n 's/.*"\(Developer ID Application: .*\)"/\1/p' | head -1)}"
[[ -n "$identity" ]] || { echo "No Developer ID Application certificate found." >&2; exit 1; }
echo "Signing as: $identity"

mkdir -p "$out"
for rid in osx-arm64 osx-x64; do
  build="$root/dist/build/$rid"
  rm -rf "$build"
  dotnet publish "$root/src/Amr" -c Release -r "$rid" -p:Version="$version" -o "$build" --nologo -v quiet
  codesign --force --timestamp --options runtime --entitlements "$entitlements" --sign "$identity" "$build/amr"
  codesign --verify --strict --verbose=2 "$build/amr"

  # notarytool takes a zip; the notarization ticket is looked up online for a bare binary
  # (stapling only works for .app, .pkg and .dmg).
  ditto -c -k "$build/amr" "$build/amr.zip"
  xcrun notarytool submit "$build/amr.zip" --keychain-profile "$profile" --wait
  rm "$build/amr.zip"

  tar -czf "$out/amr-$version-$rid.tar.gz" -C "$build" amr -C "$root" README.md LICENSE
  echo "Packaged $out/amr-$version-$rid.tar.gz"
done
