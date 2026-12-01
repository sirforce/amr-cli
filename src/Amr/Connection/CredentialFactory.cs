using System.Security.Cryptography;
using System.Text;
using Amr.Config;
using Azure.Core;
using Azure.Identity;

namespace Amr.Connection;

/// <summary>Builds Microsoft Entra ID credentials for each supported sign-in method.</summary>
public static class CredentialFactory
{
    /// <summary>Token scope for Azure Managed Redis and Azure Cache for Redis data-plane access.</summary>
    public const string RedisScope = "https://redis.azure.com/.default";

    public static string Describe(EntraCredentialKind kind) => kind switch
    {
        EntraCredentialKind.Auto => "Azure CLI → Azure Developer CLI → browser",
        EntraCredentialKind.Default => "DefaultAzureCredential",
        EntraCredentialKind.AzureCli => "Azure CLI",
        EntraCredentialKind.AzureDeveloperCli => "Azure Developer CLI",
        EntraCredentialKind.AzurePowerShell => "Azure PowerShell",
        EntraCredentialKind.Browser => "interactive browser",
        EntraCredentialKind.DeviceCode => "device code",
        EntraCredentialKind.ManagedIdentity => "managed identity",
        EntraCredentialKind.ServicePrincipal => "service principal",
        EntraCredentialKind.WorkloadIdentity => "workload identity",
        EntraCredentialKind.Environment => "environment variables",
        _ => kind.ToString(),
    };

    public static TokenCredential Create(EntraOptions o)
    {
        var tenant = o.TenantId;
        return o.Kind switch
        {
            EntraCredentialKind.Auto => new ChainedTokenCredential(
                new AzureCliCredential(new AzureCliCredentialOptions { TenantId = tenant }),
                new AzureDeveloperCliCredential(new AzureDeveloperCliCredentialOptions { TenantId = tenant }),
                Browser(o)),
            EntraCredentialKind.Default => new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                TenantId = tenant,
                ManagedIdentityClientId = o.ClientId,
            }),
            EntraCredentialKind.AzureCli => new AzureCliCredential(new AzureCliCredentialOptions { TenantId = tenant }),
            EntraCredentialKind.AzureDeveloperCli => new AzureDeveloperCliCredential(new AzureDeveloperCliCredentialOptions { TenantId = tenant }),
            EntraCredentialKind.AzurePowerShell => new AzurePowerShellCredential(new AzurePowerShellCredentialOptions { TenantId = tenant }),
            EntraCredentialKind.Browser => Browser(o),
            EntraCredentialKind.DeviceCode => DeviceCode(o),
            EntraCredentialKind.ManagedIdentity => new ManagedIdentityCredential(o.ClientId is null
                ? ManagedIdentityId.SystemAssigned
                : ManagedIdentityId.FromUserAssignedClientId(o.ClientId)),
            EntraCredentialKind.ServicePrincipal => ServicePrincipal(o),
            EntraCredentialKind.WorkloadIdentity => new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions
            {
                TenantId = tenant,
                ClientId = o.ClientId,
            }),
            EntraCredentialKind.Environment => new EnvironmentCredential(),
            _ => throw new AmrException($"Unsupported credential '{o.Kind}'.", ExitCodes.Usage),
        };
    }

    private static CachedInteractiveCredential Browser(EntraOptions o) => new CachedInteractiveCredential(
        RecordKey("browser", o),
        (record, cache) => new Interactive(new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions
        {
            TenantId = o.TenantId,
            ClientId = o.ClientId ?? DefaultPublicClientId,
            AuthenticationRecord = record,
            TokenCachePersistenceOptions = cache,
        })));

    private static CachedInteractiveCredential DeviceCode(EntraOptions o) => new CachedInteractiveCredential(
        RecordKey("device", o),
        (record, cache) => new Interactive(new DeviceCodeCredential(new DeviceCodeCredentialOptions
        {
            TenantId = o.TenantId,
            ClientId = o.ClientId ?? DefaultPublicClientId,
            AuthenticationRecord = record,
            TokenCachePersistenceOptions = cache,
            DeviceCodeCallback = (info, _) =>
            {
                Console.Error.WriteLine(info.Message);
                return Task.CompletedTask;
            },
        })));

    private static TokenCredential ServicePrincipal(EntraOptions o)
    {
        var tenant = o.TenantId ?? Environment.GetEnvironmentVariable("AZURE_TENANT_ID");
        var clientId = o.ClientId ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_ID");
        if (string.IsNullOrEmpty(tenant) || string.IsNullOrEmpty(clientId))
        {
            throw new AmrException(
                "Service principal sign-in needs --tenant and --client-id (or AZURE_TENANT_ID / AZURE_CLIENT_ID).", ExitCodes.Usage);
        }

        var certificate = o.ClientCertificatePath ?? Environment.GetEnvironmentVariable("AZURE_CLIENT_CERTIFICATE_PATH");
        if (!string.IsNullOrEmpty(certificate))
        {
            return new ClientCertificateCredential(tenant, clientId, certificate, new ClientCertificateCredentialOptions());
        }

        var secret = Environment.GetEnvironmentVariable("AZURE_CLIENT_SECRET");
        if (string.IsNullOrEmpty(secret))
        {
            throw new AmrException(
                "Service principal sign-in needs --client-certificate or the AZURE_CLIENT_SECRET environment variable.", ExitCodes.Usage);
        }

        return new ClientSecretCredential(tenant, clientId, secret);
    }

    /// <summary>The well-known Azure CLI public client, which is pre-authorized for Azure Redis and ARM.</summary>
    private const string DefaultPublicClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";

    private static string RecordKey(string kind, EntraOptions o)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}|{o.TenantId}|{o.ClientId}"));
        return $"{kind}-{Convert.ToHexStringLower(hash)[..12]}";
    }

    /// <summary>Uniform wrapper over the two interactive credential types.</summary>
    private sealed class Interactive(TokenCredential inner)
    {
        public TokenCredential Credential => inner;

        public Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext context, CancellationToken ct) => inner switch
        {
            InteractiveBrowserCredential b => b.AuthenticateAsync(context, ct),
            DeviceCodeCredential d => d.AuthenticateAsync(context, ct),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>
    /// Interactive sign-in that remembers the account between runs: tokens are kept in the OS-protected
    /// token cache (Keychain, DPAPI, libsecret) and the account record in the amr state directory, so the
    /// browser or device-code prompt only appears when the refresh token has expired.
    /// </summary>
    private sealed class CachedInteractiveCredential(
        string recordKey,
        Func<AuthenticationRecord?, TokenCachePersistenceOptions?, Interactive> factory) : TokenCredential
    {
        private readonly Lock _gate = new();
        private Task<Interactive>? _signIn;

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var inner = await EnsureSignedInAsync(requestContext, cancellationToken).ConfigureAwait(false);
            return await inner.Credential.GetTokenAsync(requestContext, cancellationToken).ConfigureAwait(false);
        }

        private Task<Interactive> EnsureSignedInAsync(TokenRequestContext context, CancellationToken ct)
        {
            lock (_gate)
            {
                // Retry after a failed/cancelled sign-in; otherwise share the single in-flight sign-in.
                if (_signIn is null || _signIn.IsFaulted || _signIn.IsCanceled)
                {
                    _signIn = SignInAsync(context, ct);
                }

                return _signIn;
            }
        }

        private async Task<Interactive> SignInAsync(TokenRequestContext context, CancellationToken ct)
        {
            if (Environment.GetEnvironmentVariable("AMR_DISABLE_TOKEN_CACHE") is { Length: > 0 })
            {
                return factory(null, null);
            }

            var path = AppPaths.AuthRecordFile(recordKey);
            var record = await LoadRecordAsync(path, ct).ConfigureAwait(false);
            var inner = factory(record, new TokenCachePersistenceOptions { Name = "amr" });
            if (record is not null)
            {
                return inner;
            }

            try
            {
                record = await inner.AuthenticateAsync(context, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPersistenceFailure(ex))
            {
                // No usable OS keyring (common on headless Linux): sign in without a persistent cache.
                inner = factory(null, null);
                await inner.AuthenticateAsync(context, ct).ConfigureAwait(false);
                return inner;
            }

            await SaveRecordAsync(path, record, ct).ConfigureAwait(false);
            return inner;
        }

        private static bool IsPersistenceFailure(Exception? ex)
        {
            for (; ex is not null; ex = ex.InnerException)
            {
                if (ex is Microsoft.Identity.Client.Extensions.Msal.MsalCachePersistenceException)
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task<AuthenticationRecord?> LoadRecordAsync(string path, CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                await using var stream = File.OpenRead(path);
                return await AuthenticationRecord.DeserializeAsync(stream, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or ArgumentException)
            {
                return null;
            }
        }

        private static async Task SaveRecordAsync(string path, AuthenticationRecord record, CancellationToken ct)
        {
            await using var stream = SecureFile.Create(path);
            await record.SerializeAsync(stream, ct).ConfigureAwait(false);
        }
    }
}
