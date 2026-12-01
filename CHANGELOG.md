# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [1.0.0] - Unreleased

First release of `amr`, a command-line client for Azure Managed Redis and any Redis 6+ server.

### Connecting and authentication
- Microsoft Entra ID sign-in with automatic credential selection: Azure CLI, Azure Developer CLI, and a browser
  sign-in that is remembered between runs. Device code, managed identity, workload identity, service principal,
  environment and DefaultAzureCredential are also supported.
- Access keys (flag, environment, hidden prompt, OS keychain, or fetched from Azure), connection strings and
  `redis://` / `rediss://` URIs. The auth mode is detected automatically.
- `--resource` lookup of Azure Managed Redis and Azure Cache for Redis through Azure Resource Manager, cached for
  7 days. `amr azure list` and `amr azure clear-cache`.
- Named profiles that never store secrets. Access keys can be kept in the OS credential store with `--store-key`,
  `profile set-key` and `profile remove-key`.
- `amr logout` to forget interactive sign-ins.

### Using Redis
- An interactive shell with Tab completion of commands, subcommands, keywords and key names, syntax highlighting,
  history, `:help` for every command, and `:keys`, `:inspect`, `:dbsize`, `:all`, `:info` and `:output`.
- A command catalog built from Redis 8, including the JSON, Search, Bloom, TimeSeries and vector set modules,
  that refreshes from the server's `COMMAND DOCS`.
- Scripting: one-shot commands, stdin and `--file` scripts, `-x`, `-r`/`-i` repeat, and byte-exact raw, text and
  JSON output, with documented exit codes.
- Clusters: keys are routed to the shard that owns them, keyless commands are pinned to one node, and
  `--all-shards` runs a command on every primary.
- RESP2 by default (`--resp 3` is optional). `INFO` and similar replies print as plain text.
- Blocking commands run on their own connection, so cancelling them can never consume data.

### Safety and security
- Confirmation for destructive, replication, topology and administrative commands.
- `--read-only` as an allow-list of read-only commands. Scripts must use `EVAL_RO` / `FCALL_RO`.
- Verification of the authenticated user after connecting and after every reconnect.
- TLS by default whenever credentials leave the machine, with warnings for unencrypted or non-Azure token use.
- Terminal escape sequences from data, errors and claims are neutralised. History is scrubbed of secrets, and
  every file amr writes is owner-only.

### Distribution
- A .NET tool (`amr-cli`) and self-contained single-file binaries for Windows, macOS and Linux (x64 and arm64).
- Signed and notarized macOS binaries.
- A Homebrew tap (`brew install sirforce/tap/amr-cli`) and winget manifests (`sirforce.amr-cli`).
