# Security policy

## Reporting a vulnerability

Please **do not** report security vulnerabilities in public issues. Use GitHub's
[private vulnerability reporting](https://github.com/sirforce/amr-cli/security/advisories/new) instead.
Include the version (`amr --version`), your OS, and steps to reproduce. We aim to acknowledge reports within a
few business days and to agree on a disclosure date with you.

## Supported versions

Security fixes go into the latest release.

## How amr protects credentials and your terminal

**Tokens and keys**

- Entra ID tokens are only held in memory.
  - Interactive sign-ins (browser and device code) are cached by the Azure Identity library in the OS protected
    store: Keychain, DPAPI or libsecret.
  - amr's state folder holds only a non-secret account record, and `amr logout` removes it.
  - `AMR_DISABLE_TOKEN_CACHE=1` turns off persistence.
- Access keys are never written to amr's config files.
  - `profile add --store-key` and `profile set-key` save keys in the OS credential store: the macOS Keychain, the
    Linux Secret Service, or a file encrypted with Windows DPAPI for the current user.
  - Profiles otherwise store only environment-variable *names*.
- A key stored for a profile is only sent to that profile's server.

**Connections**

- Keys and Entra tokens default to TLS on any non-local host. amr warns before sending credentials without TLS,
  and before sending an Entra token to a host that isn't an Azure Redis host.
- After authenticating, amr asks every shard which user it is connected as (`ACL WHOAMI`, falling back to
  `CLIENT INFO`). It refuses to continue on a mismatch, and stops the session if a reconnect comes back as a
  different user.

**Commands, history and files**

- Commands that contain secrets (`AUTH`, `HELLO … AUTH`, `ACL SETUSER`, `CONFIG SET` with passwords,
  `SENTINEL … auth-pass`, `MIGRATE … AUTH`, scripts that mention auth) are removed from history. The history and
  every other file amr writes are created readable only by you (0600).
- `--read-only` is an allow-list based on amr's built-in command metadata, so a server can't relax it.
  Destructive and administrative commands require confirmation.

**Terminal**

- Control characters in data from Redis, in server errors and in token claims are escaped before display. A
  stored value can't inject terminal escape sequences, such as OSC 52 clipboard writes or screen clears.

## Known limitations

- Passing `--access-key` on the command line exposes it to shell history and process listings. Prefer
  `AMR_ACCESS_KEY`, `--ask-key`, a stored key, or Entra ID.
- Interactive Entra sign-in uses the Azure CLI's public client ID. Tenants can't tell amr apart from the Azure
  CLI in Conditional Access or sign-in logs. Use `--client-id` with your own app registration if that matters to
  you.
- `-o json` can't represent binary values that aren't valid UTF-8 exactly; use `--raw` for those.
- macOS release binaries are signed with a Developer ID and notarized. Windows and Linux binaries aren't
  signed yet (see [ROADMAP.md](ROADMAP.md)). Verify downloads against `SHA256SUMS.txt`.
