using Amr.Config;
using Amr.Security;
using StackExchange.Redis;

namespace Amr.Connection;

/// <summary>Raw connection-related values as given on the command line (all optional).</summary>
public sealed record CliConnectionOptions
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public bool? Tls { get; init; }
    public string? ConnectionString { get; init; }
    public string? AccessKey { get; init; }
    public bool AskKey { get; init; }
    public string? User { get; init; }
    public AuthMode? Auth { get; init; }
    public EntraCredentialKind? Credential { get; init; }
    public string? TenantId { get; init; }
    public string? ClientId { get; init; }
    public string? ClientCertificatePath { get; init; }
    public string? Resource { get; init; }
    public string? ResourceGroup { get; init; }
    public string? Subscription { get; init; }
    public string? AzureDatabase { get; init; }
    public int? Db { get; init; }
    public string? Profile { get; init; }
    public bool? ReadOnly { get; init; }
    public OutputFormat? Output { get; init; }
    public int? Resp { get; init; }
    public int? TimeoutSeconds { get; init; }
    public bool RefreshAzure { get; init; }
}

public sealed record EntraOptions(
    EntraCredentialKind Kind,
    string? TenantId = null,
    string? ClientId = null,
    string? ClientCertificatePath = null);

/// <summary>Identifies an Azure Managed Redis (or Azure Cache for Redis) resource for lookup via Azure Resource Manager.</summary>
public sealed record AzureResourceRef(string Name, string? ResourceGroup, string? Subscription, string? Database);

/// <summary>Fully resolved connection settings.</summary>
public sealed record ConnectionSettings
{
    public string? Host { get; init; }
    public int Port { get; init; }
    public bool Tls { get; init; }
    public AuthMode Auth { get; init; }
    public string? ConnectionString { get; init; }
    public string? AccessKey { get; init; }
    public bool AskKey { get; init; }
    public string? User { get; init; }
    public EntraOptions Entra { get; init; } = new(EntraCredentialKind.Auto);
    public AzureResourceRef? Resource { get; init; }
    public int Db { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);
    public RedisProtocol? Protocol { get; init; }
    public string? ProfileName { get; init; }
    public bool ReadOnly { get; init; }
    public OutputFormat Output { get; init; } = OutputFormat.Auto;

    /// <summary>Ignore cached Azure resource lookups.</summary>
    public bool RefreshAzure { get; init; }

    /// <summary>Whether host and port were explicitly given (rather than defaulted).</summary>
    public bool PortExplicit { get; init; }

    public bool TlsExplicit { get; init; }

    /// <summary>Whether <see cref="Auth"/> was chosen automatically rather than requested.</summary>
    public bool AuthAutoDetected { get; init; }

    public string DisplayName => Host is null ? "(unknown)" : Port == HostNames.DefaultPort(HostNames.Classify(Host)) ? Host : $"{Host}:{Port}";

    /// <summary>Applies host-based defaults for port and TLS when they were not given explicitly.</summary>
    public ConnectionSettings WithHost(string host, int? port = null, bool? tls = null)
    {
        var kind = HostNames.Classify(host);

        // A host chosen after resolution (prompted or looked up) can still switch auto-detected auth to Entra ID.
        var auth = AuthAutoDetected && Auth == AuthMode.None && kind != HostKind.Other ? AuthMode.Entra : Auth;
        return this with
        {
            Host = host,
            Port = port ?? (PortExplicit ? Port : HostNames.DefaultPort(kind)),
            Tls = tls ?? (TlsExplicit ? Tls : HostNames.DefaultTls(host, auth)),
            Auth = auth,
        };
    }
}

/// <summary>
/// Merges command-line options, environment variables and the selected profile into
/// <see cref="ConnectionSettings"/>. Precedence: command line first. A profile chosen explicitly (<c>-P</c> or
/// <c>AMR_PROFILE</c>) then beats ambient environment variables; the implicit default profile comes after them.
/// </summary>
public sealed class SettingsResolver(Func<string, string?> env, ProfileStore profiles, ISecretStore? secrets = null)
{
    public static SettingsResolver Default => new(Environment.GetEnvironmentVariable, ProfileStore.Default, SecretStores.Current);

    public ConnectionSettings Resolve(CliConnectionOptions o)
    {
        var (profileName, profile, profileExplicit) = SelectProfile(o);

        // Command line, then (explicit profile, environment) or (environment, default profile).
        T? Pick<T>(T? cli, T? fromEnv, T? fromProfile) where T : class =>
            cli ?? (profileExplicit ? fromProfile ?? fromEnv : fromEnv ?? fromProfile);
        TV? PickValue<TV>(TV? cli, TV? fromEnv, TV? fromProfile) where TV : struct =>
            cli ?? (profileExplicit ? fromProfile ?? fromEnv : fromEnv ?? fromProfile);

        // Host may arrive as host:port, or (for convenience) as a whole connection string.
        var hostInput = Pick(o.Host, Env("AMR_HOST"), profile?.Host);
        var hostFromProfile = o.Host is null && hostInput is not null && ReferenceEquals(hostInput, profile?.Host);
        var profileConnectionString = profile?.ConnectionStringEnv is { } csVar ? Env(csVar) : null;
        var connectionString = Pick(o.ConnectionString, Env("AMR_CONNECTION_STRING"), profileConnectionString);
        string? host = null;
        int? hostPort = null;
        if (hostInput is not null)
        {
            if (HostNames.LooksLikeConnectionString(hostInput))
            {
                connectionString ??= hostInput;
            }
            else
            {
                (host, hostPort) = HostNames.SplitHostPort(hostInput);
            }
        }

        var profileKey = profile?.AccessKeyEnv is { } keyVar ? Env(keyVar) : null;
        var accessKey = Pick(o.AccessKey, Env("AMR_ACCESS_KEY") ?? Env("REDISCLI_AUTH"), profileKey);
        var keyInKeychain = accessKey is null && profile?.AccessKeyInKeychain == true;
        var resource = (o.Resource ?? profile?.Resource) is { } resName
            ? new AzureResourceRef(
                resName,
                o.ResourceGroup ?? profile?.ResourceGroup,
                o.Subscription ?? (profileExplicit ? profile?.Subscription ?? Env("AZURE_SUBSCRIPTION_ID") : Env("AZURE_SUBSCRIPTION_ID") ?? profile?.Subscription),
                o.AzureDatabase ?? profile?.AzureDatabase)
            : null;

        var auth = PickValue(o.Auth, ParseEnum<AuthMode>("AMR_AUTH"), profile?.Auth) ?? AuthMode.Auto;
        var autoDetected = auth == AuthMode.Auto;
        if (autoDetected)
        {
            auth = connectionString is not null || profile?.ConnectionStringEnv is not null ? AuthMode.ConnectionString
                : accessKey is not null || o.AskKey || keyInKeychain || profile?.AccessKeyEnv is not null ? AuthMode.Key
                : HostNames.IsAzure(host) || resource is not null ? AuthMode.Entra
                : AuthMode.None;
        }

        if (auth == AuthMode.Key && accessKey is null && !o.AskKey)
        {
            if (keyInKeychain)
            {
                // A stored key belongs to its profile's server: never send it somewhere else.
                if (!hostFromProfile && hostInput is not null
                    && !string.Equals(host ?? hostInput, profile!.Host, StringComparison.OrdinalIgnoreCase))
                {
                    throw new AmrException(
                        $"Profile '{profileName}' stores an access key for {profile.Host ?? profile.Resource}; refusing to send it to {hostInput}. " +
                        "Use --ask-key for a different server.",
                        ExitCodes.Usage);
                }

                // Read the OS keychain only when the key will actually be used.
                accessKey = (secrets ?? SecretStores.Current).Get(SecretNames.ProfileAccessKey(profileName!))
                            ?? throw new AmrException(
                                $"Profile '{profileName}' expects its access key in the OS credential store, but none is saved. Run 'amr profile set-key {profileName}'.",
                                ExitCodes.Usage);
            }
            else if (profile?.AccessKeyEnv is { } missingKeyVar)
            {
                throw new AmrException($"Profile '{profileName}' expects the access key in environment variable {missingKeyVar}, which is not set.", ExitCodes.Usage);
            }
        }

        if (auth == AuthMode.ConnectionString && connectionString is null)
        {
            throw new AmrException(
                profile?.ConnectionStringEnv is { } missingCsVar
                    ? $"Profile '{profileName}' expects the connection string in environment variable {missingCsVar}, which is not set."
                    : "--auth connection-string requires --connection-string or AMR_CONNECTION_STRING.",
                ExitCodes.Usage);
        }

        var entra = new EntraOptions(
            PickValue(o.Credential, ParseEnum<EntraCredentialKind>("AMR_CREDENTIAL"), profile?.Credential) ?? EntraCredentialKind.Auto,
            o.TenantId ?? profile?.TenantId,
            o.ClientId ?? profile?.ClientId,
            o.ClientCertificatePath ?? profile?.ClientCertificatePath);

        var explicitPort = o.Port ?? hostPort ?? profile?.Port;
        var explicitTls = o.Tls ?? profile?.Tls;
        var kind = HostNames.Classify(host);
        var resp = o.Resp ?? profile?.Resp;

        return new ConnectionSettings
        {
            Host = host,
            Port = explicitPort ?? HostNames.DefaultPort(kind),
            PortExplicit = explicitPort is not null,
            Tls = explicitTls ?? HostNames.DefaultTls(host, auth),
            TlsExplicit = explicitTls is not null,
            Auth = auth,
            AuthAutoDetected = autoDetected,
            ConnectionString = auth == AuthMode.ConnectionString ? connectionString : null,
            AccessKey = auth == AuthMode.Key ? accessKey : null,
            AskKey = o.AskKey,
            User = o.User ?? profile?.User,
            Entra = entra,
            Resource = resource,
            Db = o.Db ?? profile?.Db ?? 0,
            Timeout = TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds ?? profile?.TimeoutSeconds ?? 15)),
            Protocol = resp switch
            {
                null => null,
                2 => RedisProtocol.Resp2,
                3 => RedisProtocol.Resp3,
                _ => throw new AmrException("--resp must be 2 or 3.", ExitCodes.Usage),
            },
            ProfileName = profileName,
            ReadOnly = o.ReadOnly ?? profile?.ReadOnly ?? false,
            Output = o.Output ?? profile?.Output ?? OutputFormat.Auto,
            RefreshAzure = o.RefreshAzure,
        };
    }

    private (string? Name, ConnectionProfile? Profile, bool Explicit) SelectProfile(CliConnectionOptions o)
    {
        var explicitName = o.Profile ?? Env("AMR_PROFILE");
        var config = profiles.Load();
        if (explicitName is not null)
        {
            return config.Profiles.TryGetValue(explicitName, out var p)
                ? (explicitName, p, true)
                : throw new AmrException(
                    $"Profile '{explicitName}' not found. Run 'amr profile list' to see saved profiles.", ExitCodes.Usage);
        }

        // Fall back to the default profile only when nothing else identifies a server.
        var nothingGiven = o.Host is null && o.ConnectionString is null && o.Resource is null
                           && Env("AMR_HOST") is null && Env("AMR_CONNECTION_STRING") is null;
        if (nothingGiven && config.DefaultProfile is { } def && config.Profiles.TryGetValue(def, out var dp))
        {
            return (def, dp, false);
        }

        return (null, null, false);
    }

    private string? Env(string name) => env(name) is { Length: > 0 } v ? v : null;


    private T? ParseEnum<T>(string variable) where T : struct, Enum
    {
        var value = Env(variable);
        if (value is null)
        {
            return null;
        }

        return EnumNames<T>.TryParse(value, out var parsed)
            ? parsed
            : throw new AmrException(
                $"{variable}='{value}' is not valid. Expected one of: {string.Join(", ", EnumNames<T>.All)}.", ExitCodes.Usage);
    }
}
