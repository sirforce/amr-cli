# Releasing

Releases are cut from `main` by tagging. Signing the macOS binaries needs the maintainer's Developer ID
certificate, so the last step runs on a Mac.

## One-time setup (on the signing Mac)

1. A **Developer ID Application** certificate in the login keychain (`security find-identity -v -p codesigning`).
2. A notarization profile stored in the keychain, using an
   [app-specific password](https://support.apple.com/102654) for your Apple ID:

   ```sh
   xcrun notarytool store-credentials amr-notary --apple-id <you@example.com> --team-id <TEAMID>
   ```
3. The GitHub CLI signed in with access to this repo and the tap (`gh auth status`).

## Cutting a release

1. Update `CHANGELOG.md` and `VersionPrefix` in `Directory.Build.props`, and merge to `main`.
2. Tag and push: `git tag v1.2.3 && git push origin v1.2.3`.
   The **Release** workflow builds every platform, publishes the NuGet tool (if `NUGET_API_KEY` is set) and
   creates a **draft** GitHub release.
3. When the workflow is green, on the Mac:

   ```sh
   git checkout v1.2.3
   eng/finish-release.sh 1.2.3
   ```

   This signs and notarizes the macOS binaries, swaps them into the draft, refreshes `SHA256SUMS.txt`,
   publishes the release and pushes the Homebrew formula to `sirforce/homebrew-tap`. The winget manifests are
   written to `dist/packages/winget` for submission with
   [wingetcreate](https://github.com/microsoft/winget-create).

macOS command-line binaries can't have a notarization ticket stapled to them; Gatekeeper checks it online the
first time the binary runs. To check a download: `spctl -a -vvv -t install amr` and `codesign -dv amr`.
