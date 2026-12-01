# Authentication guide

## Microsoft Entra ID (recommended)

Azure Managed Redis uses Microsoft Entra ID by default and can disable access keys entirely. When you connect
with Entra ID, `amr` gets a token for `https://redis.azure.com/.default` and authenticates with your identity's
**object ID** as the Redis user name and the token as the password. The token is refreshed automatically for as
long as the session stays open.

### 1. Give your identity data access

An Azure role on the resource (such as Owner or Contributor) only grants management-plane access. It does **not**
grant access to the data. You also need a data access policy assignment on the cache.

**Azure Managed Redis:** open the portal, go to your cache, then **Authentication**, and add your user, group,
managed identity or service principal. Or use the CLI:

```sh
az redisenterprise database access-policy-assignment create \
  --cluster-name mycache --resource-group my-rg --database-name default \
  --access-policy-assignment-name ada --access-policy-name default \
  --object-id "$(az ad signed-in-user show --query id -o tsv)"
```

**Azure Cache for Redis:** open the portal, go to your cache, then **Data Access Configuration**, then
**Add → New Redis User**.

### 2. Sign in

```sh
az login                      # once; amr reuses this session
amr -H mycache.eastus.redis.azure.net
```

With no Azure CLI session, `amr` opens a browser. It saves the signed-in account in its state folder and keeps
the tokens in the operating system's protected store (Keychain on macOS, DPAPI on Windows, libsecret on Linux),
so you won't be asked again until the session expires. On headless Linux without a keyring, `amr` falls back to
an in-memory session.

| Situation | Command |
|---|---|
| Different tenant | `amr -H … --tenant contoso.onmicrosoft.com` |
| SSH or no browser | `amr -H … --credential device-code` |
| Azure VM, App Service or AKS with system-assigned managed identity | `amr -H … --credential managed-identity` |
| User-assigned managed identity | `amr -H … --credential managed-identity --client-id <client-id>` |
| GitHub Actions or Kubernetes workload identity | `amr -H … --credential workload-identity` |
| Service principal (secret) | `AZURE_CLIENT_SECRET=… amr -H … --credential service-principal --tenant <t> --client-id <c>` |
| Service principal (certificate) | `amr -H … --credential service-principal --tenant <t> --client-id <c> --client-certificate cert.pem` |

`:info` in interactive mode shows who you are signed in as, along with your object ID and tenant.

### How amr protects your token

- The token is requested for `https://redis.azure.com/.default`. Every Azure Redis cache your identity can reach
  accepts it, so amr sends it only over TLS by default. It warns if you use `--no-tls`, or if the host isn't an
  Azure Redis host name (for example a custom DNS alias); continue only if you trust that host.
- After connecting, amr checks that the server sees your object ID as the user. If a reconnect comes back as
  anyone else, amr stops the session.
- Interactive sign-in uses the Azure CLI's public client ID (`04b07795-8ddb-461a-bbee-02f9e1bf7b46`), so no app
  registration is needed. To use your own registration, pass `--client-id` together with `--credential browser`
  or `--credential device-code`.

### Troubleshooting

| Message | Fix |
|---|---|
| *No Entra ID credential was available* | Run `az login`, or choose a method with `--credential browser` or `--credential device-code`. |
| *Authentication … was rejected* | Your identity has no data access policy assignment (step 1), or Entra authentication is disabled on the cache. |
| *Could not connect … port 10000* | Azure Managed Redis listens on 10000 with TLS. Check firewall rules and private endpoints. |
| Signed in to the wrong account | Run `amr logout`, or pass `--tenant`. |
| *Could not confirm which user … authenticated as* | The server allows neither `ACL WHOAMI` nor `CLIENT INFO`. Set `AMR_SKIP_IDENTITY_CHECK=1` if you trust it. |
| *TLS handshake … failed* | The port doesn't speak TLS. Use the TLS port, or `--no-tls` for a local server. |

Add `--verbose` to see which credential was used and the full connection log.

## Access keys

```sh
export AMR_ACCESS_KEY='...'          # preferred: kept out of shell history and the process list
amr -H mycache.eastus.redis.azure.net

amr -H mycache.eastus.redis.azure.net --ask-key     # hidden prompt
amr -R mycache -g my-rg --auth key                  # fetched from Azure with your Entra identity
amr profile add prod -R mycache -g my-rg --auth key
amr profile set-key prod --from-azure               # fetch once, keep it in the OS keychain
```

Fetching keys from Azure requires permission to list keys (for example the Contributor role). It fails if access
keys are disabled on the cache. `--user` sets an ACL user name to go with the key.

## Connection strings

`-c` accepts the StackExchange.Redis format shown in the Azure portal and `redis://` / `rediss://` URIs:

```sh
amr -c 'mycache.eastus.redis.azure.net:10000,password=...,ssl=True,abortConnect=False'
amr -c 'rediss://default:p%40ss@mycache.eastus.redis.azure.net:10000/0'
```

For a profile, store the name of the environment variable, not the value:
`amr profile add legacy --connection-string-env LEGACY_REDIS`.
