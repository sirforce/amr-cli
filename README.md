# amr

[![CI](https://github.com/sirforce/amr-cli/actions/workflows/ci.yml/badge.svg)](https://github.com/sirforce/amr-cli/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**amr** is a command-line client for **Azure Managed Redis**. It also works with Azure Cache for Redis and any
other Redis 6+ server. If you know `redis-cli`, you already know how to use it. amr adds:

- **Microsoft Entra ID sign-in that just works.** It reuses your `az login` session or opens a browser once and
  remembers you. Managed identity, workload identity, service principals and device code are also supported.
- **Access keys and connection strings**, with keys kept in your OS keychain rather than in files.
- **Connect by resource name.** `amr -R mycache` looks up the endpoint in Azure for you.
- **An interactive shell** with Tab completion of commands, subcommands, keywords and key names, syntax
  highlighting, history, and `:help` for every Redis command.
- **Scripting support:** byte-exact raw output, JSON output, stdin input, and documented exit codes.
- **Production guardrails:** confirmations for destructive and administrative commands, and a `--read-only`
  mode that only allows commands Redis marks as read-only.
- **Cluster awareness:** keys go to the shard that owns them, and `--all-shards` runs a command on every shard.

```text
$ amr -H mycache.eastus.redis.azure.net
amr 1.0.0 — connected to mycache.eastus.redis.azure.net (TLS)
Redis 7.4.2 (cluster, 3 shard(s), RESP2) · Entra ID as ada@contoso.com
Type :help for help, Tab to complete, ↑/↓ for history, :quit to exit.
mycache> SET greeting "hello world" EX 3600
OK
mycache> HGETALL user:42
1) "name"
2) "Ada"
3) "plan"
4) "pro"
mycache> :inspect user:42
```

## Contents

- [Install](#install)
- [Quick start](#quick-start)
- [Authentication](#authentication)
- [Interactive mode](#interactive-mode)
- [Scripting](#scripting)
- [Profiles and stored keys](#profiles-and-stored-keys)
- [Clusters](#clusters)
- [Safety](#safety)
- [Differences from redis-cli](#differences-from-redis-cli)
- [Configuration reference](#configuration-reference)
- [Contributing, security and license](#contributing-security-and-license)

## Install

| Method | Command |
|---|---|
| Homebrew (macOS, Linux) | `brew install sirforce/tap/amr-cli` |
| winget (Windows) | `winget install sirforce.amr-cli` (coming soon) |
| .NET tool (needs the .NET 10 runtime) | `dotnet tool install --global amr-cli` (coming soon) |
| Standalone binary | Download `amr-<version>-<platform>` from [Releases](https://github.com/sirforce/amr-cli/releases) and put `amr` on your `PATH`. |
| From source | `git clone https://github.com/sirforce/amr-cli && cd amr-cli && dotnet run --project src/Amr -- --help` |

Release binaries are self-contained single files for Windows, macOS and Linux on x64 and arm64. The macOS
binaries are signed with a Developer ID and notarized by Apple. Windows binaries aren't code-signed yet, so
SmartScreen may ask before the first run. Checksums are in `SHA256SUMS.txt` on each release.

## Quick start

```sh
# Azure Managed Redis with Entra ID (reuses `az login`, otherwise opens a browser once)
amr -H mycache.eastus.redis.azure.net

# Find the cache by name. The lookup is cached for 7 days; --refresh forces a new one.
amr -R mycache -g my-resource-group
amr azure list

# One command, then exit
amr -H mycache.eastus.redis.azure.net GET user:42

# Access key: environment variable, hidden prompt, OS keychain, or fetched from Azure
AMR_ACCESS_KEY='...' amr -H mycache.eastus.redis.azure.net
amr -H mycache.eastus.redis.azure.net --ask-key
amr -R mycache --auth key

# Connection string from the Azure portal, or a URI
amr -c 'mycache.eastus.redis.azure.net:10000,password=...,ssl=True'
amr -u rediss://default:secret@mycache.eastus.redis.azure.net:10000

# Local Redis (redis-cli style flags work too)
amr -h localhost -p 6379
```

Default ports and TLS:

| Host | Port | TLS |
|---|---|---|
| Azure Managed Redis (`*.redis.azure.net`) | 10000 | on |
| Azure Cache for Redis (`*.redis.cache.windows.net`) | 6380 | on |
| Any other host | 6379 | on if a key or token is sent to another machine; off for `localhost` |

## Authentication

`--auth auto` is the default and decides for you:

1. If you give a connection string, it's used.
2. Otherwise, if you give an access key, it's used.
3. Otherwise, Azure hosts and `--resource` sign in with **Microsoft Entra ID**.
4. Otherwise (local servers), no authentication.

You can force a mode with `--auth entra|key|connection-string|none`.

With Entra ID, `--credential` chooses how you sign in:

| `--credential` | Use it for |
|---|---|
| `auto` *(default)* | Developers: Azure CLI, then Azure Developer CLI, then an interactive browser. The browser sign-in is remembered in the OS credential store. |
| `azure-cli`, `azd`, `powershell` | A specific developer tool's session. |
| `browser`, `device-code` | Interactive sign-in. `device-code` works over SSH. |
| `managed-identity` | Azure VMs, App Service, Container Apps, AKS. Add `--client-id` for a user-assigned identity. |
| `workload-identity` | Kubernetes workload identity, GitHub Actions OIDC. |
| `service-principal` | Automation: `--tenant`, `--client-id`, and `--client-certificate` or `AZURE_CLIENT_SECRET`. |
| `environment`, `default` | Standard `AZURE_*` variables, or the Azure SDK's full `DefaultAzureCredential` chain. |

Your identity needs a **data access policy assignment** on the cache. See
[docs/authentication.md](docs/authentication.md) for setup, for what amr does to protect tokens and keys, and
for troubleshooting. `amr logout` forgets interactive sign-ins.

> **Design choice:** interactive sign-in uses the Azure CLI's public client ID, so no app registration is needed.
> The trade-off is that Conditional Access policies and sign-in logs show "Azure CLI". Pass `--client-id` to use
> your own app registration.

## Interactive mode

Run `amr` with a server but no command.

| Key | Action |
|---|---|
| <kbd>Tab</kbd> / <kbd>Ctrl</kbd>+<kbd>Space</kbd> | Complete commands, subcommands (`CONFIG GET`), keywords (`EX`, `NX`, …) and key names. Completions follow your casing. |
| <kbd>↑</kbd> / <kbd>↓</kbd> | History. Type a prefix first to filter it. |
| <kbd>F1</kbd> | Show the syntax of the command you're typing. |
| <kbd>Ctrl</kbd>+<kbd>C</kbd> | Clear the line, or cancel a running command or subscription. |
| <kbd>Ctrl</kbd>+<kbd>D</kbd> | Exit. |

Built-in commands start with `:`, so they never clash with Redis commands:

| Command | Description |
|---|---|
| `:help [command]` | Help for amr, or the syntax and summary of any Redis command (`:help CLIENT LIST`). |
| `:keys [pattern] [type] [limit]` | List keys on **every shard** using SCAN (safe in production, unlike `KEYS`). |
| `:inspect <key>` | Type, TTL, memory, encoding and contents, formatted for the type (hash/zset tables, pretty JSON, streams, …). |
| `:dbsize`, `:all <command>` | Count keys on every shard; run any command on every shard. |
| `:info` | Endpoint, server, nodes, signed-in identity and current settings. |
| `:output auto\|text\|raw\|json`, `:readonly [on\|off]`, `:timing [on\|off]` | Change settings for this session. |
| `:history [n]`, `:refresh`, `:clear`, `:quit` | History, reload command docs from the server, clear the screen, exit. |

Arguments follow redis-cli quoting rules: `"double quotes"` support `\n`, `\t`, `\"` and `\xHH`; `'single
quotes'` are literal. If you paste several lines, each runs as its own command. Commands that contain secrets
(`AUTH`, `ACL SETUSER`, `CONFIG SET …pass…`, scripts that mention auth) are never saved to history, and the
history file can only be read by you.

## Scripting

```sh
amr -P prod GET user:42                          # one command; the exit code reflects success
amr -P prod -o json HGETALL user:42 | jq .       # JSON output
amr -P prod -r 10 -i 1 INFO stats                # repeat every second (like redis-cli -r / -i)
cat commands.txt | amr -P dev                    # one command per line; '#' starts a comment
amr -P dev -f seed.redis                         # the same, from a file
cat config.json | amr -P dev -x SET app:config   # stdin becomes the last argument (binary-safe)
amr -P dev --raw GET image:1 > image.png         # raw output is byte-exact
amr -P dev -- ZADD scores -1 alice               # use -- before arguments that look like options
```

| `-o` format | Description |
|---|---|
| `auto` | The default: `text` on a terminal, `raw` when piped. |
| `text` | Like redis-cli: `(integer) 1`, quoted strings, numbered nested lists. `INFO`, `CLIENT LIST` and `CLUSTER NODES` print as plain text. |
| `raw` (or `--raw`) | Bare values, one per line, byte-exact. Empty values and nils keep their own lines. On a terminal, control characters are escaped. |
| `json` | One JSON document per command. Errors are `{"error": "..."}` so output stays aligned with input. Binary values that aren't valid UTF-8 can't be shown exactly in JSON; use `--raw` for those. |

When you run a command or script, stdout carries only results, and diagnostics go to stderr. In JSON mode,
errors also appear on stdout so each command still produces one document.

| Exit code | Meaning |
|---|---|
| 0 | Success |
| 1 | A command returned an error |
| 2 | Invalid arguments or configuration |
| 3 | Could not connect, sign in, or confirm the authenticated user |
| 4 | Blocked by `--read-only`, or a required confirmation was declined or missing (`--yes` gives it) |
| 130 | Cancelled with Ctrl+C. Remaining script lines are not sent. |

## Profiles and stored keys

Profiles save connections. **A profile file never contains a secret.** Keys come from the OS keychain,
environment variables, Azure, or a prompt.

```sh
amr profile add prod -R prod-cache -g prod-rg --read-only --default
amr profile add dev -H dev.westus.redis.azure.net --credential device-code
amr profile add legacy -H old.redis.cache.windows.net --auth key --store-key   # prompts, saves in keychain
amr profile set-key prod --from-azure      # fetch the key once with your Entra identity
amr profile add ci -H ci.eastus.redis.azure.net --auth key --access-key-env CI_REDIS_KEY
amr profile list                           # -o json for scripts
amr -P dev                                 # or AMR_PROFILE=dev
```

Stored keys live in the macOS login Keychain, the Linux Secret Service (GNOME Keyring or KWallet), or a
DPAPI-encrypted file tied to your Windows account. A stored key is only ever sent to its own profile's server.
If you point a profile at a different host, amr refuses to use the key.

Files live in `~/.config/amr` (config) and `~/.local/state/amr` (history, caches). On Windows they're under
`%APPDATA%\amr` and `%LOCALAPPDATA%\amr`. Set `AMR_HOME` to put everything in one folder. Files are created
readable only by you.

## Clusters

Azure Managed Redis with the OSS clustering policy, and Redis Cluster in general, splits keys across shards.

- Each key goes to the shard that owns it. Multi-key commands need their keys in the same slot: use hash tags
  like `{user:42}:profile`. Otherwise you get a `CROSSSLOT` error.
- Commands that act on one server (`DBSIZE`, `SCAN`, `KEYS`, `INFO`, `SLOWLOG`, …) run on a single shard, and amr
  warns you. A whole session uses the same shard, so `SCAN` cursors stay valid.
- `--all-shards` (or `:all`) runs a command on every primary node:

```text
$ amr -P prod --all-shards DBSIZE
── 10.0.0.4:8500 ──
(integer) 41210
── 10.0.0.5:8500 ──
(integer) 40987
```

`-o json` gives `{ "endpoint": reply, ... }` and `--raw` gives `endpoint<TAB>value` lines. With the Enterprise
clustering policy, the cache has a single endpoint that already combines results from all shards, and amr says
so.

## Safety

- **Confirmation** is required for destructive, replication, cluster-topology and other administrative commands:
  `FLUSHALL`, `KEYS`, `REPLICAOF`, `FAILOVER`, `CONFIG SET`, `CLUSTER FORGET`, `MODULE LOAD`, `ACL SETUSER`,
  `SAVE`, and so on. Without a terminal, pass `--yes`.
- **`--read-only`** (or `readOnly` in a profile) works as an allow-list. Only commands Redis flags as read-only,
  plus a few harmless ones such as `PING`, `INFO`, `CONFIG GET` and `CLIENT LIST`, can run. Scripts must use
  `EVAL_RO` / `FCALL_RO`, and unknown commands are refused.
- **Authentication is verified.** After connecting with a password, amr asks every shard which user it is
  connected as. It refuses to continue if that isn't the user you asked for. If a reconnect comes back as a
  different user, amr stops running commands.
- **Credentials are protected in transit.** Keys and Entra tokens default to TLS on any non-local host, and amr
  warns before sending them unencrypted or sending a token to a non-Azure host.
- **Untrusted text is neutralised.** Control characters in data are escaped before display, so a stored value
  can't write to your clipboard or rewrite your screen.

## Differences from redis-cli

- `-h` is help when used on its own, and a host when followed by a value (`amr -h localhost`). `-r` is repeat,
  `-i` is the interval, `-x` reads stdin, and `--raw` matches redis-cli.
- **`MONITOR` and `WATCH` aren't supported**, because amr shares one connection for many commands. Use Lua
  scripts or functions for optimistic locking.
- **`SELECT` is tracked by amr itself.** It applies to every later command and is refused on clusters, where
  only database 0 exists.
- **Blocking commands** (`BLPOP`, `XREAD BLOCK`, …) run on their own connection. They wait as long as the server
  says, and Ctrl+C really abandons them.
- **RESP2 is the default**, as in redis-cli. `--resp 3` enables RESP3 maps, sets, doubles and booleans.
- **Valid UTF-8 text is shown as-is** (`"café"`), where redis-cli escapes it.

## Configuration reference

Run `amr --help` and `amr <command> --help` for every option. Environment variables:

| Variable | Purpose |
|---|---|
| `AMR_HOST`, `AMR_PROFILE` | Default server or profile. A profile given with `-P` takes precedence over `AMR_HOST`. |
| `AMR_ACCESS_KEY` (or `REDISCLI_AUTH`), `AMR_CONNECTION_STRING` | Credentials |
| `AMR_AUTH`, `AMR_CREDENTIAL` | Defaults for `--auth` and `--credential` |
| `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET`, `AZURE_SUBSCRIPTION_ID` | Standard Azure settings |
| `AMR_HOME` | Put config and state in one folder |
| `AMR_DISABLE_TOKEN_CACHE` | Don't persist interactive sign-ins |
| `AMR_SKIP_IDENTITY_CHECK=1` | Skip user verification, for servers that allow neither `ACL WHOAMI` nor `CLIENT INFO` |
| `NO_COLOR` | Disable colors |

Shell completion for options, values, profile names and Redis commands:

```sh
eval "$(amr completion bash)"                         # ~/.bashrc
eval "$(amr completion zsh)"                          # ~/.zshrc
amr completion pwsh | Out-String | Invoke-Expression  # $PROFILE
amr completion fish | source                          # ~/.config/fish/config.fish
```

## Contributing, security and license

Contributions are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) for building and testing against Redis in
Docker, and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md). Report vulnerabilities privately as described in
[SECURITY.md](SECURITY.md). Planned work is in [ROADMAP.md](ROADMAP.md).

[MIT](LICENSE) © 2026 Brent Ferree
