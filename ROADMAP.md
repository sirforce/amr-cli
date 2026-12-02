# Roadmap

This is where amr is headed. It's a plan, not a promise. Ideas and pull requests are welcome; open an issue to
discuss larger changes first.

## Before the first public release

- [x] **macOS binaries signed with a Developer ID and notarized** (`eng/sign-macos.sh`, see
  [RELEASING.md](RELEASING.md)). Command-line binaries can't be stapled; Gatekeeper checks online.
- [ ] **More release signing**
  - Move macOS signing into CI (certificate and notary key as secrets) instead of the maintainer's Mac.
  - Windows: Authenticode signing for the `win-*` builds.
  - Build provenance attestations (`actions/attest-build-provenance`) for every artifact.
- [ ] **Release pipeline hardening**
  - Grant `contents: write` only to the release job, and use `persist-credentials: false`.
  - Pin actions and `wingetcreate` by SHA, and validate the tag in the first job.
  - Use NuGet Trusted Publishing (OIDC) instead of a long-lived API key, behind a protected `release` environment.
  - Use lock files with locked-mode restore, and fully reproducible (deterministic) builds.
- [ ] Publish the Homebrew tap (`sirforce/homebrew-tap`) and the first winget submission.

## Later

- Composite cursor for `SCAN` over every shard (`--all-shards SCAN` with a single cursor).
- A dedicated Entra ID app registration as an alternative to the Azure CLI client ID (optional; see SECURITY.md).
- `--format` templates for custom output, and CSV output for tabular replies.
- Redis Sentinel connections.
- A `WATCH` / `MULTI` mode that uses a dedicated connection.
- Streaming of very large replies without buffering them in memory.
